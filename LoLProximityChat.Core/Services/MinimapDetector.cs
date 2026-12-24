namespace LoLProximityChat.Core.Services
{
    public enum TrackingState { Scanning, Locked }

    // Finds the local champion on a minimap capture (plain RGBA, top-down rows, the minimap only) and follows it.
    // No Windows dependency, so the whole thing runs in the Linux tests; MinimapTracker only captures and runs the model.
    //
    // Ported from LoLProxChat (danthi123, AGPL-3.0), src/services/tracking.ts and tracking-helpers.ts at commit f78993a,
    // reduced to: own-team icon = a teal ring (fill band, or a round ring round teal art), the annulus check from
    // docs/plans/2026-06-03-cv-ring-annulus-detection.md, the camera rectangle's dwell to tell our icon from a
    // teammate's, prediction + jump radius + continuity while locked, merged icons followed as a pair, and the
    // classifier only as support (normalized, smoothed, re-acquisition), the wrong-lock evidence, an enemy icon
    // drawn over ours (occlusionStep). Left out: RESET, the covered icon's centre correction.
    // Not in tracking.ts: every icon is followed (IconTracks) and ours is one track (OthersTracks, Follow).
    public sealed class MinimapDetector
    {
        public sealed record Blob(bool Teal, int Pixels, float Cx, float Cy, int MinX, int MaxX, int MinY, int MaxY, float FillRatio)
        {
            public int Width => MaxX - MinX + 1;
            public int Height => MaxY - MinY + 1;
        }

        public readonly record struct AnnulusFeatures(double RingTeal, double CenterTeal)
        {
            public double Score => RingTeal - CenterTeal;
        }

        // Provisional, from his Garen crops (ring_teal >= 0.10: 90 % recall, 93 % specificity); re-tune on our captures
        public const double RingMin = 0.10, AnnulusMin = 0.05;

        // The icon is ~8.7 % of the minimap's side (tracking.ts: Math.round(width * 0.087))
        public static int IconDiamFor(int minimapSize) => Math.Max(6, (int)(minimapSize * 0.087f));

        // Own-team (teal) and enemy (red) champion icons in a frame
        public static List<Blob> FindIcons(byte[] rgba, int w, int h, int iconDiam)
        {
            var mask = Dilate(CreateMask(rgba, w, h), w, h);
            return FindIcons(mask, w, h, iconDiam, FindBlobs(mask, w, h));
        }

        // ── Tracking state ─────────────────────────────────────────────────────
        // All positions below are region pixels (0..size), floats; game units only at the edges.
        private const double TunedFps = 8;               // tracking.ts TUNED_FPS: its EMAs were tuned per frame at 8 fps
        private const double ForcedReacquireHoldMs = 5000, ClassifierEveryMs = 500;
        private const float ClsFollowThreshold = 0.2f, FarReacquireThreshold = 0.9f, FarReacquireMinRaw = 0.3f;
        private const double MaxStackedMs = 15_000;
        // tracking.ts normalizes once any icon clears 0.005. On our capture teammates' raw scores reach 0.02 (99th pct
        // 0.018 over 140 labelled icons) while ours, when the model sees it at all, is 0.04-0.4: at 0.005 a teammate's
        // noise became a sure 1.0 whenever ours was hidden (05:17 jump to the fountain).
        private const float NormalizeFloor = 0.03f;
        private const int BystanderVouchRuns = 3;
        private const double SplitSettleMs = 2000;

        private int _size, _diam;
        public TrackingState State { get; private set; } = TrackingState.Scanning;
        // The icon itself was found on the last frame (not extrapolated, not held)
        public bool Seen { get; private set; }
        // Last reported position in game units (0-15000), extrapolated during a hold; null before the first lock
        public (float x, float y)? Position { get; private set; }
        // The enemy champion icons of the last frame, in game units, for the server's fog of war rule (#71). Given while ours
        // is lost and while dead too. Empty = the minimap shows none; null = nothing to read (no frame yet, a blank capture).
        public List<(float x, float y)>? Enemies { get; private set; }
        public string Debug { get; private set; } = "";
        // From the Live API (isDead), set by the caller. LoLProxChat tracking.ts onDeath / onRespawn (f78993a): while dead
        // nothing is tracked (no lock on a teammate), the respawn rescans from scratch.
        public bool Dead { get; set; }
        private bool _wasDead;
        private double _respawnMs = double.NegativeInfinity, _respawnBaseSeenMs;
        // after a respawn only our base is searched, for up to 15 s; 1.5 s with no icon in a base ends that early
        // (our icon hidden, or isDead flipped late and we are already walking out): it would mute us
        private const double RespawnBaseMs = 15_000, RespawnBaseEmptyMs = 1_500;
        // Region pixel of the last position, and the smoothed classifier score per icon ("cx,cy"), for the Debug recorder
        public (float x, float y)? LastPixel => _last;
        public Dictionary<string, float> Scores => _clsSmoothed.GroupBy(s => $"{s.x:F0},{s.y:F0}").ToDictionary(g => g.Key, g => g.First().score);
        public (int x0, int y0, int x1, int y1)? CameraBox { get; private set; }

        private (float x, float y)? _last;
        private float _velX, _velY;
        private double _lastTickMs = -1, _dtSec = 1 / TunedFps;
        private double _holdStartMs, _scanStartMs = -1, _lastMovementMs, _lastLockChangeMs = double.NegativeInfinity;
        private int _lockedTicks;
        private (float x, float y)? _lostAt;
        private double _lostAtMs;
        private (float x, float y)? _lastSeenGame;

        // classifier: smoothed (normalized to the best icon in view, then EMA) and raw scores, by icon centre
        private List<(float x, float y, float score)> _clsSmoothed = new(), _clsRaw = new();
        private double _lastClsRunMs = double.NegativeInfinity;
        private bool _hasClassifier;

        // merged with a teammate's icon (StackStep)
        private bool _stacked, _stackWasWide;
        private double _stackSinceMs;
        private int _stackPeakPixels, _fullIconPixels;
        private (float x, float y)? _stackOffset, _stackPartner, _lastClean;
        private double _lastCleanMs;
        private List<Blob> _stackBlobs = new();

        // icons left beside where we were lost: someone else's, until the classifier vouches for them
        // evidence that the lock is on a teammate (tracking-helpers.ts nextWrongLockEvidence)
        private const int WrongLockRuns = 6;
        private const double WrongLockMinMs = 4000, WrongLockStaleMs = 3000;
        private (float x, float y)? _wrongBest, _wrongLockTarget;
        private int _wrongRuns;
        private double _wrongFirstMs, _wrongLastMs;

        // an enemy icon drawn over ours (tracking.ts occlusionStep / noteIconCoverage, tracking-helpers.ts
        // findOccluder / isPossibleOccluder, f78993a): ours shrank under it then vanished, so we hold there
        private const float CoveredPixelFraction = 0.7f;
        private const double OccluderGraceMs = 500, MaxOccludedMs = 10_000;
        private List<Blob> _occluderBlobs = new();
        private bool _occluded, _lastSeenPartlyCovered;
        private double _occludedSinceMs, _occluderLastSeenMs;
        private (float x, float y) _occlusionAnchor, _occluderOffset;
        private int _occluderTrackId;

        private sealed class Bystander { public float X, Y; public int Vouched; public double LastRunMs; }
        private List<Bystander> _bystanders = new();
        private List<Blob> _bystanderBlobs = new();

        // every icon followed frame to frame; ours is the track _oursId (0: none)
        private readonly IconTracks _tracks = new();
        private readonly CameraDwell _dwell;
        public MinimapDetector() => _dwell = new CameraDwell(_tracks);
        private int _oursId;

        /// <summary>Skin matching (SkinAwareScorer.IsTeammate): (x, y, nowMs, scanning) → the icon is a teammate's.</summary>
        public Func<float, float, double, bool, bool>? IsTeammate;

        /// <summary>One frame: the minimap only, RGBA rows top-down. <paramref name="classify"/> (optional) gets the
        /// own-team icons at most every 500 ms and returns, for each, the model's probability that it is our champion.
        /// Returns <see cref="Position"/>.</summary>
        public (float x, float y)? Process(byte[] rgba, int w, int h, double nowMs,
                                           Func<IReadOnlyList<Blob>, float[]>? classify = null)
        {
            if (w != _size) { bool dead = Dead; Reset(); Dead = dead; _size = w; _diam = IconDiamFor(w); }
            _dtSec = _lastTickMs < 0 ? 1 / TunedFps : Math.Clamp((nowMs - _lastTickMs) / 1000, 0, 1);
            _lastTickMs = nowMs;
            _hasClassifier = classify != null;
            Seen = false;

            var mask = Dilate(CreateMask(rgba, w, h), w, h);
            var all = FindBlobs(mask, w, h);
            var found = FindIcons(mask, w, h, _diam, all);
            Enemies = IsBlank(rgba) ? null : FindEnemies(mask, w, h, all, found, nowMs);

            if (Dead)
            {
                if (!_wasDead) OnDeath();
                Debug = "dead";
                return Position;
            }
            if (_wasDead) OnRespawn(nowMs);

            var icons = ExcludeBystanders(found.Where(b => b.Teal).ToList());
            _stackBlobs = all.Where(IsPossibleStack).ToList();
            _occluderBlobs = all.Where(IsPossibleOccluder).ToList();

            var (white, viewport) = BuildWhiteMasks(rgba, w, h);
            CameraBox = DescribeViewport(viewport, w, h);
            // Skin match hook (#39): icons it keeps calling a teammate's are still scored, never followed
            var mates = IsTeammate is { } isMate ? icons.Where(b => isMate(b.Cx, b.Cy, nowMs, State == TrackingState.Scanning)).ToList() : [];
            if (mates.Count > 0) icons = icons.Except(mates).ToList();
            var own = icons.Concat(_bystanderBlobs).Concat(mates).ToList();
            _tracks.Update(own, _occluderBlobs, nowMs, _diam);
            if (_tracks.Get(_oursId) is { Matched: true })
                foreach (var t in _tracks.All) if (t.Teal && t.Matched && t.Id != _oursId) t.SeenWithOurs = true;
            _dwell.Update(CameraBox, nowMs, _dtSec * 1000, _diam);

            if (classify != null && own.Count > 0 && nowMs - _lastClsRunMs >= ClassifierEveryMs)
            {
                _lastClsRunMs = nowMs;
                var raw = classify(own);
                UpdateClassifierScores(own, raw);
                WeighWrongLock(own, raw, nowMs);
            }

            float WhiteScore(Blob b) => WhitePixelScore(b, white, viewport, w, h);
            if (State == TrackingState.Scanning) HandleScanning(icons, WhiteScore, nowMs);
            else HandleLocked(icons, WhiteScore, nowMs);
            if (State == TrackingState.Locked && _last is { } held) _tracks.Pin(_oursId, held.x, held.y, nowMs);

            Debug = $"{icons.Count} ally icon(s) · camera {(CameraBox != null ? "seen" : "not seen")}" +
                    (_stacked ? " · merged with a teammate" : "") +
                    $" · {_tracks.All.Count(t => t.Matched)} tracked, ours #{_oursId}" +
                    (_holdStartMs > 0 ? $" · lost {(nowMs - _holdStartMs) / 1000:F1}s" : "") +
                    (_clsSmoothed.Count > 0 ? $" · best score {_clsSmoothed.Max(s => s.score):F2}" : "");
            return Position;
        }

        public void Reset()
        {
            State = TrackingState.Scanning;
            Seen = false;
            Position = null;
            Enemies = null;
            _enemyTracks.Reset(); _vanishedLastSeenMs.Clear();
            _last = null; _lastSeenGame = null; _lostAt = null;
            _velX = _velY = 0;
            _holdStartMs = _lastMovementMs = 0; _lockedTicks = 0;
            _scanStartMs = _lastTickMs = -1;
            _lastLockChangeMs = _lastClsRunMs = _respawnMs = double.NegativeInfinity;
            _wrongRuns = 0; _wrongLockTarget = null;
            Dead = _wasDead = false;
            _clsSmoothed = new(); _clsRaw = new();
            _stacked = false; _stackOffset = _stackPartner = _lastClean = null;
            _bystanders = new(); _bystanderBlobs = new();
            ResetOcclusion();
            _dwell.Reset();
            _tracks.Reset(); _oursId = 0;
        }

        // Only a lock knows where the body is (his deathPosition)
        private void OnDeath()
        {
            _wasDead = true;
            Position = State == TrackingState.Locked ? _lastSeenGame : null;
            _holdStartMs = 0;
            _stacked = false;
            ResetOcclusion();
        }

        private void OnRespawn(double now)
        {
            _wasDead = false;
            State = TrackingState.Scanning;
            Position = null;
            _last = null; _lastSeenGame = null; _lostAt = null; _lastClean = null;
            _velX = _velY = 0;
            _holdStartMs = 0; _lockedTicks = 0;
            _scanStartMs = now;
            _respawnMs = _respawnBaseSeenMs = now;
            _wrongRuns = 0; _wrongLockTarget = null;
            _stacked = false;
            _bystanders = new(); _bystanderBlobs = new();
            ResetOcclusion();
            _dwell.Reset();
            _oursId = 0;
        }

        private (float x, float y) ToGame(float px, float py)
            => (Math.Clamp(px / _size, 0f, 1f) * 15000f, (1f - Math.Clamp(py / _size, 0f, 1f)) * 15000f);

        private static float Dist(float ax, float ay, float bx, float by) => MathF.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

        private void Report(float px, float py, bool seen)
        {
            _last = (px, py);
            Position = ToGame(px, py);
            if (!seen) return;
            Seen = true;
            _lastSeenGame = Position;
        }

        // ── Scanning (tracking.ts handleScanning) ──────────────────────────────
        private void HandleScanning(List<Blob> icons, Func<Blob, float> white, double now)
        {
            if (_scanStartMs < 0) _scanStartMs = now;
            // a bystander with our movement path drawn from it is us after all
            var pathed = _bystanderBlobs.Where(b => white(b) > 0).ToList();
            if (pathed.Count > 0)
            {
                _bystanders.RemoveAll(o => pathed.Any(b => b.Cx == o.X && b.Cy == o.Y));
                _bystanderBlobs = _bystanderBlobs.Except(pathed).ToList();
                icons = icons.Concat(pathed).ToList();
            }
            if (now - _respawnMs < RespawnBaseMs)
            {
                if (icons.Any(b => InBase(ToGame(b.Cx, b.Cy)))) _respawnBaseSeenMs = now;
                else if (now - _respawnBaseSeenMs >= RespawnBaseEmptyMs) _respawnMs = double.NegativeInfinity;
            }
            bool baseOnly = now - _respawnMs < RespawnBaseMs;
            if (icons.Count == 0) return;

            // wait for the classifier's smoothing to settle (half that without one)
            if (now - _scanStartMs < (_hasClassifier ? 1000 : 500)) return;

            // the icon the player has kept on screen while the others were not is us
            if (CameraDwell.Favourite(_dwell.Readings()) is { } fav && !BeyondReach(fav.X, fav.Y, now, baseOk: true)
                && (!baseOnly || InBase(ToGame(fav.X, fav.Y)))
                && NearestBlob(icons, fav.X, fav.Y, NearField) is { } pick)
            {
                LockOn(pick, now, $"camera, on screen {fav.Dwell:P0}");
                return;
            }

            var cls = icons.Select(b => ClsScore(b, _clsSmoothed)).ToList();
            bool usable = _hasClassifier && cls.Any(s => s > 0);
            Blob? best = null; float bestScore = float.NegativeInfinity;
            for (int i = 0; i < icons.Count; i++)
            {
                var b = icons[i];
                float ws = white(b), ring = Math.Min(1f, b.Pixels * (1 - b.FillRatio) / 200f);
                float score = usable ? (cls[i] * 0.45f + ws * 0.25f + ring * 0.10f) / 0.80f
                                     : (ws * 0.35f + ring * 0.25f) / 0.60f;
                // after losing us: an icon nothing identifies, further than we could have walked, is someone else
                // (white pixels alone do not identify; in a base a movement path does: a recall lands there)
                // Deviation from tracking.ts: we respawn in our fountain, so the first lock after a death is taken there.
                // He leans on the classifier; on our captures it often cannot tell us (Zed skin 29 read as Jhin, #52),
                // and the rescan locked a teammate mid-map for up to a minute.
                if (baseOnly && !InBase(ToGame(b.Cx, b.Cy))) continue;
                if (_lostAt != null)
                {
                    bool identified = usable && cls[i] >= 0.5f && ClsScore(b, _clsRaw) >= FarReacquireMinRaw;
                    if (!identified && BeyondReach(b.Cx, b.Cy, now, baseOk: ws >= 0.5f)) continue;
                }
                if (score > bestScore) { bestScore = score; best = b; }
            }
            if (best != null) LockOn(best, now, $"composite {bestScore:F2}");
        }

        private float NearField => Math.Max(10, _diam);

        // tracking-helpers.ts rescanReachPx / isInBaseZone
        private bool BeyondReach(float x, float y, double now, bool baseOk)
        {
            if (_lostAt is not { } lost) return false;
            double reach = _diam * 2 + 8 * Math.Max(0, now - _lostAtMs) / 1000;
            if (Dist(x, y, lost.x, lost.y) <= reach) return false;
            return !baseOk || !InBase(ToGame(x, y));
        }

        private static bool InBase((float x, float y) p)
        {
            const float r = 0.2f * 15000f;
            return MathF.Sqrt(p.x * p.x + p.y * p.y) <= r || Dist(p.x, p.y, 15000f, 15000f) <= r;
        }

        private void LockOn(Blob b, double now, string why)
        {
            State = TrackingState.Locked;
            _velX = _velY = 0;
            _lockedTicks = 0;
            _holdStartMs = 0;
            _lostAt = null;
            _stacked = false;
            ResetOcclusion();
            _bystanders.Clear();
            _lastLockChangeMs = now;
            _wrongRuns = 0; _wrongLockTarget = null;
            _oursId = _tracks.Of(b)?.Id ?? 0;
            // a fresh lock after a scan: who was "seen with ours" was relative to an ours given up (maybe a wrong one)
            foreach (var t in _tracks.All) t.SeenWithOurs = false;
            Report(b.Cx, b.Cy, seen: true);
            Console.WriteLine($"[Tracker] LOCKED ({why}) pixel=({b.Cx:F0},{b.Cy:F0}) game=({Position!.Value.x:F0},{Position.Value.y:F0})");
        }

        // ── Locked (tracking.ts handleLocked) ──────────────────────────────────
        private void HandleLocked(List<Blob> icons, Func<Blob, float> white, double now)
        {
            if (_last is not { } last) { State = TrackingState.Scanning; return; }

            // past 5 s of hold the extrapolation is noise: rescan, keeping anything beside where we were out of it
            if (_holdStartMs > 0 && now - _holdStartMs >= ForcedReacquireHoldMs)
            {
                _lostAt = last;
                _lostAtMs = now;
                foreach (var b in icons)
                    if (Dist(b.Cx, b.Cy, last.x, last.y) <= _diam * 2 && !_bystanders.Any(o => Dist(o.X, o.Y, b.Cx, b.Cy) < 1))
                        _bystanders.Add(new Bystander { X = b.Cx, Y = b.Cy, LastRunMs = _lastClsRunMs });
                State = TrackingState.Scanning;
                _holdStartMs = 0;
                _stacked = false;
                ResetOcclusion();
                _scanStartMs = now;
                Console.WriteLine("[Tracker] Lost for 5 s, scanning again");
                return;
            }

            // the model has kept saying, run after run, that the icon we follow is not us and another one is
            if (_wrongLockTarget is { } wt)
            {
                _wrongLockTarget = null;
                if (NearestBlob(icons, wt.x, wt.y, NearField) is { } named)
                {
                    Console.WriteLine("[Tracker] The model keeps naming another icon, not the one we follow: moving to it");
                    Acquire(named, now, "classifier, wrong lock");
                    return;
                }
            }

            if (CameraSwitch(icons, last, now)) return;

            if (_stacked && FindStack(last) == null && ResolveStackExit(icons, last) is { } partner) icons.Remove(partner);

            if (icons.Count == 0)
            {
                if (!StackStep(last, now) && !OcclusionStep(last, now)) Extrapolate(now);
                return;
            }

            var pred = (x: last.x + _velX, y: last.y + _velY);
            double holdSec = _holdStartMs > 0 ? (now - _holdStartMs) / 1000 : 0;
            float maxJump = Math.Max(20, (float)Math.Round(_diam * 2.0)) + (holdSec > 0 ? (float)Math.Round(_diam * holdSec) : 0);

            // the model recognised something on its last run; when it doesn't, follow as without a classifier
            // (from the raw output: smoothed scores decay but stay above 0 for ~100 s after the model goes silent)
            bool clsHeard = _hasClassifier && _clsRaw.Any(c => c.score >= NormalizeFloor);
            // Phase 1: best icon within jump range; inside the near field continuity alone is enough
            Blob? phase1 = null; float best = float.NegativeInfinity;
            float maxSq = maxJump * maxJump, nearSq = NearField * NearField;
            var mates = OthersTracks(icons);
            foreach (var b in icons)
            {
                if (mates.Contains(b)) continue;
                float dl = Dist(b.Cx, b.Cy, last.x, last.y), dp = Dist(b.Cx, b.Cy, pred.x, pred.y);
                if (dl * dl > maxSq) continue;
                float pos = 1 - dp * dp / maxSq, cls = ClsScore(b, _clsSmoothed);
                bool near = Math.Min(dp * dp, dl * dl) < nearSq;
                // Beyond the near field the classifier has to vouch for it. Deviation from tracking.ts: without a
                // classifier (champion unknown to the model) a movement path has to, or the hold's growing radius
                // hands the lock to the nearest teammate, the very failure #39 describes.
                if (!near && (clsHeard ? cls < ClsFollowThreshold : white(b) <= 0)) continue;
                float score = clsHeard ? (pos * 0.35f + cls * 0.30f + white(b) * 0.20f) / 0.85f
                                             : (pos * 0.45f + white(b) * 0.25f) / 0.70f;
                if (score > best) { best = score; phase1 = b; }
            }

            // covered by an enemy icon: we have not gone anywhere, so no looking for ourselves across the map
            if (phase1 == null && (StackStep(last, now) || OcclusionStep(last, now))) return;

            // Phase 2: the classifier re-acquires us anywhere, the surer the further that is
            if (phase1 == null && _hasClassifier)
            {
                if (_holdStartMs == 0) _holdStartMs = now;
                holdSec = (now - _holdStartMs) / 1000;
                double stationary = _lastMovementMs > 0 ? (now - _lastMovementMs) / 1000 : 0;
                float ordinary = stationary > 3 ? 0.85f : holdSec > 1.0 ? 0.35f : 0.5f;
                Blob? pick = null; float pickScore = 0;
                foreach (var b in icons)
                {
                    float cls = ClsScore(b, _clsSmoothed);
                    if (cls < ReacquireThreshold(b, ordinary, holdSec) || cls <= pickScore) continue;
                    pick = b; pickScore = cls;
                }
                if (pick != null) { Acquire(pick, now, $"classifier {pickScore:F2}"); return; }
            }

            if (phase1 == null)
            {
                if (_lockedTicks == 0) _holdStartMs = now;
                Extrapolate(now);
                return;
            }

            Follow(phase1, last, now);
        }

        // Deviation from tracking.ts, where an icon inside the near field is followed on continuity alone: an icon
        // carrying the track of one seen on screen with ours is that teammate, not ours (18/12 capture, 25:58 - 26:14:
        // ours vanished in a fight and the teammate beside it was taken; a teammate we walked through came out where
        // we were held). Not one grown past an icon: ours may have merged into it; not one the model names: the lock
        // was wrong (25:51).
        private HashSet<Blob> OthersTracks(List<Blob> icons)
        {
            float single = _diam * 1.2f;
            return icons.Where(b => _tracks.Of(b) is { } t && t.Id != _oursId && t.SeenWithOurs && b.Width <= single && b.Height <= single
                                    && !NamedByModel(b)) // unless the model or the skin match names it
                        .ToHashSet();
        }

        // Not our movement path: on game1 it vouched for teammates our path passed in fights (+25 s wrong).
        // An icon back beside us for under 2 s (a merge that split: the tracks may have swapped ids) needs less: the
        // model's best icon, over its noise floor.
        private bool NamedByModel(Blob b)
        {
            float raw = ClsScore(b, _clsRaw);
            if (raw >= FarReacquireMinRaw) return true;
            bool split = _tracks.Of(b) is { } t && _lastTickMs - t.RunStartMs < SplitSettleMs
                         && _last is { } l && Dist(b.Cx, b.Cy, l.x, l.y) <= _diam * 2;
            return split && raw >= NormalizeFloor && ClsScore(b, _clsSmoothed) >= 0.5f;
        }

        // tracking-helpers.ts reacquireThresholdAt + FAR_REACQUIRE_MIN_RAW: further than we could have travelled
        // (and outside a base) needs the model all but certain, and its raw output to say something too
        private float ReacquireThreshold(Blob b, float ordinary, double holdSec)
        {
            if (_lastSeenGame is not { } seen) return ordinary;
            var at = ToGame(b.Cx, b.Cy);
            if (Dist(at.x, at.y, seen.x, seen.y) <= 2500 + 700 * Math.Max(0, holdSec) || InBase(at)) return ordinary;
            return ClsScore(b, _clsRaw) < FarReacquireMinRaw ? float.PositiveInfinity : Math.Max(ordinary, FarReacquireThreshold);
        }

        // Phase-2 / camera success (acquireViaClassifier): snap there, forget the velocity
        private void Acquire(Blob b, double now, string why)
        {
            _lastLockChangeMs = now;
            _wrongRuns = 0; _wrongLockTarget = null;
            _bystanders.Clear();
            _velX = _velY = 0;
            _lockedTicks++;
            _stacked = false;
            ResetOcclusion();
            _oursId = _tracks.Of(b)?.Id ?? 0;
            Report(b.Cx, b.Cy, seen: true);
            Console.WriteLine($"[Tracker] Re-acquired via {why} at pixel=({b.Cx:F0},{b.Cy:F0})");
        }

        // Phase-1 success (finalizeLockedFrame): velocity EMA kept frame-rate independent
        private void Follow(Blob b, (float x, float y) last, double now)
        {
            bool overlapped = FindOccluder(_occluderBlobs, (b.Cx, b.Cy)) != null;
            if (!overlapped && b.Width <= _diam * 1.2f && b.Height <= _diam * 1.2f)
            {
                _lastClean = (b.Cx, b.Cy);
                _lastCleanMs = now;
                _fullIconPixels = b.Pixels;
            }
            // tracking.ts noteIconCoverage: a covered icon shrinks for a frame or two before it vanishes, a recall
            // takes a whole one away at once
            ResetOcclusion();
            _lastSeenPartlyCovered = overlapped && _fullIconPixels > 0 && b.Pixels < _fullIconPixels * CoveredPixelFraction;
            float old = (float)Math.Pow(0.5, TunedFps * _dtSec);
            _velX = _velX * old + (b.Cx - last.x) * (1 - old);
            _velY = _velY * old + (b.Cy - last.y) * (1 - old);
            if (Dist(b.Cx, b.Cy, last.x, last.y) > 3) _lastMovementMs = now;
            _lockedTicks = 0;
            _holdStartMs = 0;
            _stacked = false;
            // a blob carrying a teammate's track (two icons overlapping, read as one) does not make it ours, unless the
            // model or the skin match names it: then the flag was wrong (set during a wrong lock) and the track is ours
            if (_tracks.Of(b) is { } t && (!t.SeenWithOurs || _tracks.Get(_oursId) == null || NamedByModel(b)))
            {
                _oursId = t.Id;
                t.SeenWithOurs = false;
            }
            Report(b.Cx, b.Cy, seen: true);
        }

        private void Extrapolate(double now)
        {
            _lockedTicks++;
            if (_holdStartMs == 0) _holdStartMs = now;
            // a jump can latch a huge velocity: champions move ~2 px a tick at most
            float mag = MathF.Sqrt(_velX * _velX + _velY * _velY);
            if (mag > 10) { _velX *= 10 / mag; _velY *= 10 / mag; }
            if (Math.Abs(_velX) + Math.Abs(_velY) > 0.1f && _last is { } l)
            {
                Report(Math.Clamp(l.x + _velX, 0, _size - 1), Math.Clamp(l.y + _velY, 0, _size - 1), seen: false);
                float decay = (float)Math.Pow(0.7, TunedFps * _dtSec);
                _velX *= decay; _velY *= decay;
            }
        }

        // The camera keeps showing another icon and hardly ever ours: we are on a teammate (tracking.ts cameraSwitch)
        private bool CameraSwitch(List<Blob> icons, (float x, float y) last, double now)
        {
            if (now - _lastLockChangeMs < CameraDwell.SwitchCooldownMs || _holdStartMs > 0 || _stacked || _occluded) return false;
            if (InBase(ToGame(last.x, last.y))) return false;
            // the model recognising the icon we follow outranks where the camera has been
            if (NearestBlob(icons, last.x, last.y, NearField) is { } ours && ClsScore(ours, _clsRaw) >= FarReacquireMinRaw) return false;
            var readings = _dwell.Readings();
            var followed = CameraDwell.Near(readings, last.x, last.y, NearField);
            if (CameraDwell.SwitchTarget(readings, followed) is not { } target || Dist(target.X, target.Y, last.x, last.y) <= NearField) return false;
            if (NearestBlob(icons, target.X, target.Y, NearField) is not { } pick) return false;
            Console.WriteLine($"[Tracker] The camera hardly shows the icon we follow ({followed!.Dwell:P0}), moving to the one it keeps on screen ({target.Dwell:P0})");
            Acquire(pick, now, "camera");
            return true;
        }

        private static Blob? NearestBlob(IEnumerable<Blob> blobs, float x, float y, float radius)
        {
            Blob? best = null; float bestD = radius;
            foreach (var b in blobs)
            {
                float d = Dist(b.Cx, b.Cy, x, y);
                if (d <= bestD) { best = b; bestD = d; }
            }
            return best;
        }

        // ── An enemy icon drawn over ours (tracking.ts occlusionStep / holdOccluded, f78993a) ──
        // Starts only on the first frame ours is missing, after it was seen partly covered, once between sightings;
        // lasts while an enemy icon stays on the anchor (500 ms grace), 10 s at most. Not a hold: we keep being sent.
        private bool OcclusionStep((float x, float y) last, double now)
        {
            if (!_occluded)
            {
                if (_holdStartMs != 0 || _lockedTicks != 0 || _occludedSinceMs > 0 || !_lastSeenPartlyCovered) return false;
                if (FindOccluder(_occluderBlobs, last) is not { } o) return false;
                _occluded = true;
                _occludedSinceMs = _occluderLastSeenMs = now;
                _occlusionAnchor = o;
                // the enemy icon's track: walking together under it, the hold walks with it (19/12 2-player test)
                var red = _tracks.All.Where(t => !t.Teal && t.Matched).MinBy(t => Dist(t.X, t.Y, o.x, o.y));
                _occluderTrackId = red != null && Dist(red.X, red.Y, o.x, o.y) <= _diam ? red.Id : 0;
                _occluderOffset = red != null ? (o.x - red.X, o.y - red.Y) : (0, 0);
                Console.WriteLine("[Tracker] Own icon covered by an enemy icon, holding there until it reappears");
            }
            else if (now - _occludedSinceMs > MaxOccludedMs) return StopOccluded("the 10 s cap");
            else if (_tracks.Get(_occluderTrackId) is { Matched: true } red)
            {
                _occlusionAnchor = (red.X + _occluderOffset.x, red.Y + _occluderOffset.y);
                _occluderLastSeenMs = now;
            }
            else if (FindOccluder(_occluderBlobs, _occlusionAnchor) != null) _occluderLastSeenMs = now;
            else if (now - _occluderLastSeenMs > OccluderGraceMs) return StopOccluded("no enemy icon left on the spot");

            _lockedTicks++;
            _holdStartMs = 0;
            _velX = _velY = 0;
            Report(_occlusionAnchor.x, _occlusionAnchor.y, seen: true);
            return true;
        }

        private bool StopOccluded(string why)
        {
            _occluded = false;
            Console.WriteLine($"[Tracker] Own icon no longer taken as covered ({why}), holding as lost");
            return false;
        }

        private void ResetOcclusion()
        {
            _occluded = _lastSeenPartlyCovered = false;
            _occludedSinceMs = 0;
        }

        // The enemy icon over `at`, or none: one icon within an icon's width, or a merged pair (a 2v1) whose extent
        // reaches within half an icon and whose centre is within 1.5 icons; its point nearest `at`
        private (float x, float y)? FindOccluder(List<Blob> reds, (float x, float y) at)
        {
            float radius = NearField, single = _diam * 1.6f, bestD = float.PositiveInfinity;
            (float x, float y)? best = null;
            foreach (var b in reds)
            {
                (float x, float y) p;
                float d;
                if (b.Width <= single && b.Height <= single)
                {
                    p = (b.Cx, b.Cy);
                    d = Dist(p.x, p.y, at.x, at.y);
                    if (d > radius) continue;
                }
                else
                {
                    p = (Math.Clamp(at.x, b.MinX, b.MaxX), Math.Clamp(at.y, b.MinY, b.MaxY));
                    d = Dist(p.x, p.y, at.x, at.y);
                    if (d > radius / 2 || Dist(b.Cx, b.Cy, at.x, at.y) > _diam * 1.5f) continue;
                }
                if (d < bestD) { best = p; bestD = d; }
            }
            return best;
        }

        // Red ring-like blobs up to ~2.6 icons across (two enemy icons that touch); structures fail the fill test
        private bool IsPossibleOccluder(Blob b)
        {
            if (b.Teal || b.Pixels < 15 || b.FillRatio > 0.40f || b.FillRatio < 0.08f) return false;
            float lo = _diam * 0.6f, hi = _diam * 2.6f;
            return b.Width >= lo && b.Height >= lo && b.Width <= hi && b.Height <= hi;
        }

        // ── Our icon merged with a teammate's (tracking-helpers.ts isPossibleStack / findStack / positionInStack,
        //    tracking.ts stackStep / resolveStackExit) ──
        private bool IsPossibleStack(Blob b)
        {
            if (!b.Teal || b.Pixels < 15 || b.FillRatio > 0.60f || b.FillRatio < 0.08f) return false;
            float single = _diam * 1.6f, hi = _diam * 3.2f, lo = _diam * 0.6f;
            if (b.Width <= single && b.Height <= single) return false;
            return b.Width >= lo && b.Height >= lo && b.Width <= hi && b.Height <= hi;
        }

        private Blob? FindStack((float x, float y) at)
        {
            float pad = _diam * 0.5f;
            Blob? best = null; float bestD = float.PositiveInfinity;
            foreach (var b in _stackBlobs)
            {
                if (at.x < b.MinX - pad || at.x > b.MaxX + pad || at.y < b.MinY - pad || at.y > b.MaxY + pad) continue;
                float d = Dist(b.Cx, b.Cy, at.x, at.y);
                if (d > _diam * 1.5f || d >= bestD) continue;
                best = b; bestD = d;
            }
            return best;
        }

        // Nearest point to `toward` where an icon centre fits inside the merged blob: keeps us on our side of the pair
        private (float x, float y) PositionInStack(Blob b, (float x, float y) toward)
        {
            float r = _diam / 2f;
            static float Clamp(float v, float lo, float hi) => lo > hi ? (lo + hi) / 2 : Math.Min(hi, Math.Max(lo, v));
            return (Clamp(toward.x, b.MinX + r, b.MaxX + 1 - r), Clamp(toward.y, b.MinY + r, b.MaxY + 1 - r));
        }

        // Follow the pair on our side, without a hold (a hold would disown us after 2 s, then rescan onto the teammate)
        private bool StackStep((float x, float y) last, double now)
        {
            if (FindStack(last) is not { } stack) return false;
            if (!_stacked)
            {
                // only on the first frame ours is missing: partway through a hold it may be a recall
                if (_holdStartMs != 0 || _lockedTicks != 0) return false;
                _stacked = true;
                _stackSinceMs = now;
                var clean = _lastClean is { } c && now - _lastCleanMs <= 10_000 ? c : last;
                var start = PositionInStack(stack, clean);
                _stackOffset = (start.x - stack.Cx, start.y - stack.Cy);
                _stackPeakPixels = stack.Pixels;
                _stackWasWide = Math.Max(stack.Width, stack.Height) > _diam * 2.1f;
                Console.WriteLine("[Tracker] Own icon merged with a teammate's, following the pair");
            }
            else
            {
                if (Math.Max(stack.Width, stack.Height) > _diam * 2.1f) _stackWasWide = true;
                _stackPeakPixels = Math.Max(_stackPeakPixels, stack.Pixels);
                // three or more merged: after we leave a pair is still there, so watch for an icon's worth of pixels gone
                float iconPx = _fullIconPixels > 0 ? _fullIconPixels : stack.Pixels / 2f;
                if (_stackWasWide && (stack.Pixels < _stackPeakPixels - iconPx * 0.6f || now - _stackSinceMs > MaxStackedMs))
                {
                    _stacked = false;
                    _stackOffset = null;
                    return false;
                }
            }
            var off = _stackOffset ?? (0, 0);
            var p = PositionInStack(stack, (stack.Cx + off.x, stack.Cy + off.y));
            _stackOffset = (p.x - stack.Cx, p.y - stack.Cy);
            _stackPartner = (2 * stack.Cx - p.x, 2 * stack.Cy - p.y);
            float old = (float)Math.Pow(0.5, TunedFps * _dtSec);
            _velX *= old; _velY *= old;
            _lockedTicks++;
            _holdStartMs = 0;
            Report(p.x, p.y, seen: true);
            return true;
        }

        // The pair split: if ours is not where we were, the icon left on the partner's side is theirs, not ours
        private Blob? ResolveStackExit(List<Blob> icons, (float x, float y) last)
        {
            var partner = _stackPartner;
            _stacked = false;
            _stackPartner = _stackOffset = null;
            float half = _diam * 0.5f;
            if (NearestBlob(icons, last.x, last.y, half) != null || partner is not { } pt) return null;
            if (NearestBlob(icons, pt.x, pt.y, half) is not { } theirs) return null;
            _bystanders.Add(new Bystander { X = theirs.Cx, Y = theirs.Cy, LastRunMs = _lastClsRunMs });
            Console.WriteLine("[Tracker] Own icon gone from beside a teammate's, not taking theirs for ours");
            return theirs;
        }

        // Followed frame to frame (a quarter icon at most); released when lost from view or vouched for 3 runs in a row
        private List<Blob> ExcludeBystanders(List<Blob> icons)
        {
            _bystanderBlobs = new();
            if (_bystanders.Count == 0) return icons;
            float step = Math.Max(3, _diam * 0.25f);
            var kept = new List<Bystander>();
            foreach (var o in _bystanders)
            {
                var match = NearestBlob(icons.Except(_bystanderBlobs), o.X, o.Y, step);
                if (match == null) continue;
                if (_lastClsRunMs != o.LastRunMs)
                {
                    o.LastRunMs = _lastClsRunMs;
                    o.Vouched = ClsScore(match, _clsSmoothed) >= 0.5f ? o.Vouched + 1 : 0;
                }
                if (o.Vouched >= BystanderVouchRuns) continue;
                o.X = match.Cx; o.Y = match.Cy;
                kept.Add(o);
                _bystanderBlobs.Add(match);
            }
            _bystanders = kept;
            return icons.Except(_bystanderBlobs).ToList();
        }

        // ── Classifier support (tracking.ts updateClassifierScores / getClassifierScore) ──
        // Normalized to the best icon in view (the model ranks better than it scores) unless none clears NormalizeFloor,
        // then smoothed per icon (EMA 0.4) so one bad crop does not flip anything.
        private void UpdateClassifierScores(List<Blob> icons, float[] raw)
        {
            if (raw.Length != icons.Count) return;
            float max = raw.Max();
            float tol = Math.Max(5f, _diam * 0.6f);
            var smoothed = new List<(float, float, float)>();
            var rawList = new List<(float, float, float)>();
            for (int i = 0; i < icons.Count; i++)
            {
                var b = icons[i];
                float norm = max >= NormalizeFloor ? raw[i] / max : 0;
                float prior = -1, bestD = tol;
                foreach (var (x, y, s) in _clsSmoothed)
                {
                    float d = Dist(b.Cx, b.Cy, x, y);
                    if (d < bestD) { bestD = d; prior = s; }
                }
                smoothed.Add((b.Cx, b.Cy, prior >= 0 ? prior * 0.6f + norm * 0.4f : norm));
                rawList.Add((b.Cx, b.Cy, raw[i]));
            }
            _clsSmoothed = smoothed;
            _clsRaw = rawList;
        }

        // tracking.ts weighWrongLock + tracking-helpers.ts nextWrongLockEvidence (f78993a): a run supports "wrong lock"
        // when the icon we follow scores <= 0.1 and one other icon, more than an icon away, is the clear favourite
        // (normalized >= 0.99); six such runs naming the same icon over 4 s, none stale, move the lock there.
        // Silent runs (nothing over NormalizeFloor) are neutral; any other run resets.
        // Deviation: his also needs the followed icon to stand still (his case was a ward), because his floor (0.005)
        // lets a weak model's noise count. Ours (0.03) only counts runs where the model recognises something, and on
        // our capture the wrong lock was a teammate walking off while the model named us for 30 s (09:04-09:35).
        private void WeighWrongLock(List<Blob> icons, float[] raw, double now)
        {
            if (raw.Length != icons.Count) return;
            if (_wrongRuns > 0 && now - _wrongLastMs > WrongLockStaleMs) _wrongRuns = 0;
            if (State != TrackingState.Locked || _last is not { } last || _lockedTicks > 0 || _stacked) return;
            float max = raw.Max();
            if (max < NormalizeFloor) return;
            int followed = -1, best = -1;
            float fd = NearField;
            for (int i = 0; i < icons.Count; i++)
            {
                float d = Dist(icons[i].Cx, icons[i].Cy, last.x, last.y);
                if (d <= fd) { followed = i; fd = d; }
            }
            for (int i = 0; i < icons.Count; i++)
                if (i != followed && (best < 0 || raw[i] > raw[best])) best = i;
            bool supports = followed >= 0 && best >= 0 && raw[followed] / max <= 0.1f && raw[best] / max >= 0.99f
                            && Dist(icons[best].Cx, icons[best].Cy, icons[followed].Cx, icons[followed].Cy) > _diam;
            if (!supports) { _wrongRuns = 0; return; }
            var b = (icons[best].Cx, icons[best].Cy);
            if (_wrongRuns > 0 && _wrongBest is { } wb && Dist(b.Item1, b.Item2, wb.x, wb.y) > _diam) _wrongRuns = 0;
            if (_wrongRuns == 0) _wrongFirstMs = now;
            _wrongRuns++;
            _wrongBest = b;
            _wrongLastMs = now;
            if (_wrongRuns >= WrongLockRuns && now - _wrongFirstMs >= WrongLockMinMs)
            {
                _wrongRuns = 0;
                _wrongLockTarget = b;
            }
        }

        private float ClsScore(Blob b, List<(float x, float y, float score)> scores)
        {
            float tol = Math.Max(5f, _diam * 0.6f), best = 0, bestD = float.PositiveInfinity;
            foreach (var (x, y, s) in scores)
            {
                float d = Dist(b.Cx, b.Cy, x, y);
                if (d < tol && d < bestD) { bestD = d; best = s; }
            }
            return best;
        }

        // ── White pixels: movement path vs camera rectangle (tracking.ts buildWhiteMasks / countWhiteNearBlob) ──
        internal static (byte[] white, byte[] viewport) BuildWhiteMasks(byte[] px, int w, int h)
        {
            const int Run = 12; // white pixels in a row = an edge of the camera rectangle
            var white = new byte[w * h];
            var viewport = new byte[w * h];
            for (int i = 0; i < w * h; i++)
                if (px[i * 4] > 200 && px[i * 4 + 1] > 200 && px[i * 4 + 2] > 200) white[i] = 1;
            for (int y = 0; y < h; y++)
                for (int x = 0, rs = -1; x <= w; x++)
                {
                    bool on = x < w && white[y * w + x] == 1;
                    if (on && rs < 0) rs = x;
                    else if (!on && rs >= 0) { if (x - rs >= Run) for (int k = rs; k < x; k++) viewport[y * w + k] = 1; rs = -1; }
                }
            for (int x = 0; x < w; x++)
                for (int y = 0, rs = -1; y <= h; y++)
                {
                    bool on = y < h && white[y * w + x] == 1;
                    if (on && rs < 0) rs = y;
                    else if (!on && rs >= 0) { if (y - rs >= Run) for (int k = rs; k < y; k++) viewport[k * w + x] = 1; rs = -1; }
                }
            return (white, viewport);
        }

        // White pixels round the icon (outside its own box) that are not the camera rectangle: our movement path
        private float WhitePixelScore(Blob b, byte[] white, byte[] viewport, int w, int h)
        {
            int pad = Math.Max(4, (int)Math.Round(_diam * 0.3));
            int x0 = Math.Max(0, b.MinX - pad), y0 = Math.Max(0, b.MinY - pad);
            int x1 = Math.Min(w - 1, b.MaxX + pad), y1 = Math.Min(h - 1, b.MaxY + pad);
            int count = 0;
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                if (x >= b.MinX && x <= b.MaxX && y >= b.MinY && y <= b.MaxY) continue;
                int i = y * w + x;
                if (white[i] == 1 && viewport[i] == 0) count++;
            }
            return Math.Min(1f, count / 8f);
        }

        // The camera rectangle (tracking-helpers.ts describeViewportCenter): the two strongest rows and columns of
        // marked pixels, far enough apart, about as long as the box, a plausible share of the map. Null when unreadable.
        public static (int x0, int y0, int x1, int y1)? DescribeViewport(byte[] viewport, int w, int h, int minRunPx = 12)
        {
            var rows = new int[h]; var cols = new int[w];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (viewport[y * w + x] == 1) { rows[y]++; cols[x]++; }
            if (OpposingEdges(rows, minRunPx, h * 0.04) is not { } re || OpposingEdges(cols, minRunPx, w * 0.04) is not { } ce) return null;
            int spanX = ce.far - ce.near, spanY = re.far - re.near;
            if (spanX > w * 0.70 || spanY > h * 0.70) return null;
            static bool Agree(int edge, int span) => span > 0 && edge / (double)span is >= 0.5 and <= 2.0;
            if (!Agree(re.strength, spanX) || !Agree(ce.strength, spanY)) return null;
            return (ce.near, re.near, ce.far, re.far);
        }

        private static (int near, int far, int strength)? OpposingEdges(int[] counts, int minRun, double minSep)
        {
            int primary = -1;
            for (int i = 0; i < counts.Length; i++) if (primary < 0 || counts[i] > counts[primary]) primary = i;
            if (primary < 0 || counts[primary] < minRun) return null;
            int secondary = -1;
            for (int i = 0; i < counts.Length; i++)
            {
                if (Math.Abs(i - primary) < minSep || counts[i] < minRun) continue;
                if (secondary < 0 || counts[i] > counts[secondary]) secondary = i;
            }
            if (secondary < 0 || counts[secondary] * 2 < counts[primary]) return null;
            return (Math.Min(primary, secondary), Math.Max(primary, secondary), counts[secondary]);
        }

        // ── Which own-team icon the player keeps on screen (tracking-helpers.ts CameraDwell) ──
        // Players keep their own champion in view most of the time, any one teammate only now and then. Each icon is
        // followed frame to frame; its dwell is the share of readable-camera time it spent inside the rectangle, over 30 s.
        private sealed class CameraDwell
        {
            public const double WindowMs = 30_000, MinReadableMs = 10_000, High = 0.6, Low = 0.2, SwitchCooldownMs = 15_000;
            private const double TrackTtlMs = 5_000, MinReadableShare = 0.5;

            public sealed record Reading(float X, float Y, double Dwell, double ReadableMs, double SeenMs);
            // on IconTracks' tracks (they used to be matched here, nearest first, each frame)
            private readonly IconTracks _tracks;
            public CameraDwell(IconTracks tracks) => _tracks = tracks;

            public void Reset() { foreach (var t in _tracks.All) t.Samples.Clear(); }

            private double _now;
            public void Update((int x0, int y0, int x1, int y1)? box, double now, double dtMs, int diam)
            {
                _now = now;
                double m = diam * 0.25;
                foreach (var t in _tracks.All)
                {
                    if (t.Teal && t.Matched)
                    {
                        bool inView = box is { } b && t.X >= b.x0 - m && t.X <= b.x1 + m && t.Y >= b.y0 - m && t.Y <= b.y1 + m;
                        t.Samples.Add((now, Math.Min(dtMs, 500), box != null, inView));
                    }
                    t.Samples.RemoveAll(s => s.t <= now - WindowMs);
                }
            }

            public List<Reading> Readings() => _tracks.All.Where(t => t.Teal && t.Samples.Count > 0 && _now - t.LastSeenMs <= TrackTtlMs).Select(t =>
            {
                double seen = t.Samples.Sum(s => s.dt), readable = t.Samples.Where(s => s.readable).Sum(s => s.dt);
                double inView = t.Samples.Where(s => s.inView).Sum(s => s.dt);
                return new Reading(t.X, t.Y, readable > 0 ? inView / readable : 0, readable, seen);
            }).ToList();

            private static bool Counts(Reading r) => r.ReadableMs >= MinReadableMs && r.ReadableMs >= MinReadableShare * r.SeenMs;

            // On screen most of a full window while every other icon was not; two who stay together block each other
            public static Reading? Favourite(List<Reading> readings)
            {
                var ready = readings.Where(Counts).ToList();
                var high = ready.Where(r => r.Dwell >= High).ToList();
                if (high.Count != 1) return null;
                return ready.Any(r => r != high[0] && r.Dwell > Low) ? null : high[0];
            }

            // The icon we follow is hardly ever on screen, and exactly one other one mostly is
            public static Reading? SwitchTarget(List<Reading> readings, Reading? followed)
            {
                if (followed == null || !Counts(followed) || followed.Dwell > Low) return null;
                var high = readings.Where(r => r != followed && Counts(r) && r.Dwell >= High).ToList();
                return high.Count == 1 ? high[0] : null;
            }

            public static Reading? Near(List<Reading> readings, float x, float y, float radius)
            {
                Reading? best = null; float bestD = radius;
                foreach (var r in readings)
                {
                    float d = Dist(r.X, r.Y, x, y);
                    if (d <= bestD) { best = r; bestD = d; }
                }
                return best;
            }
        }

        // ── The enemy icons the minimap draws (#71) ──
        private const double MaxCoveredEnemyMs = 3000;
        private readonly IconTracks _enemyTracks = new();
        private readonly Dictionary<int, double> _vanishedLastSeenMs = new(); // id of a vanished icon's track -> last time it was seen

        private List<(float x, float y)> FindEnemies(byte[] mask, int w, int h, List<Blob> all, List<Blob> icons, double now)
        {
            // no wider than one icon and taken for one: its centre. Any other red shape: the icon rings in it, if any.
            // Rings come last: a pair can give a position too many, and the server keeps the first 10.
            float single = _diam * 1.2f;
            var lone = icons.Where(b => !b.Teal && b.Width <= single && b.Height <= single).ToList();
            var rings = all.Where(b => !b.Teal && !lone.Any(i => (i.MinX, i.MinY, i.MaxX, i.MaxY) == (b.MinX, b.MinY, b.MaxX, b.MaxY)))
                           .SelectMany(b => IconRings(b, mask, w, h)).ToList();
            var allies = icons.Where(b => b.Teal).Concat(all.Where(b => b.Teal && Math.Max(b.Width, b.Height) > single).SelectMany(b => IconRings(b, mask, w, h))).ToList();
            // a whole ring is a better reading than a sliver there; a sliver is better than the middle of a crescent's box
            bool Whole(Blob b) => OutlineShare(mask, w, h, (int)b.Cx, (int)b.Cy, 2) >= RingOutlineMin;
            var slivers = allies.Select(a => Sliver(a, allies, mask, w, h)).OfType<Blob>()
                .Where(s => !lone.Concat(rings).Any(e => Dist(e.Cx, e.Cy, s.Cx, s.Cy) <= _diam * 0.3f && Whole(e))).ToList();
            lone.RemoveAll(b => slivers.Any(s => Dist(b.Cx, b.Cy, s.Cx, s.Cy) <= _diam * 0.5f) && !Whole(b));
            var sure = lone.Concat(slivers).ToList();
            var enemies = sure.Concat(rings).ToList();
            _enemyTracks.Update([], enemies, now, _diam);

            // Ported from LoLProxChat (camera-hearing.ts updateRiders, ENEMY_HIDDEN_NEAR_DIAMS, f78993a): an enemy icon that
            // vanishes right against an ally's is under it and goes where it goes, or left when that ally is gone.
            // 3 s at most, not his 6 (#69): it may as well have stepped into a brush there.
            var covered = new List<(float x, float y)>();
            foreach (var t in _enemyTracks.All)
            {
                if (t.Matched) { _vanishedLastSeenMs.Remove(t.Id); continue; }
                if (t.WasMatched) _vanishedLastSeenMs[t.Id] = t.LastSeenMs;
                if (!_vanishedLastSeenMs.TryGetValue(t.Id, out var lastSeen)) continue;
                var over = allies.Select(b => (x: b.Cx, y: b.Cy)).Where(p => Dist(p.x, p.y, t.X, t.Y) <= _diam * 0.7f).ToList();
                if (over.Count == 0 || now - lastSeen > MaxCoveredEnemyMs) { _vanishedLastSeenMs.Remove(t.Id); continue; }
                var at = over.MinBy(p => Dist(p.x, p.y, t.X, t.Y));
                _enemyTracks.Pin(t.Id, at.x, at.y, now);
                covered.Add(at);
            }
            return sure.Select(b => (b.Cx, b.Cy)).Concat(covered).Concat(rings.Select(b => (b.Cx, b.Cy)))
                .Select(p => ToGame(p.Item1, p.Item2)).ToList();
        }

        // Every icon ring in a blob: overlapping icons make one. LoLProxChat (camera-hearing.ts iconsInBlob, f78993a)
        // counts them from the blob's size and spreads them along it, which misplaces a diagonal pair and counts a minion
        // wave as champions. Here an icon is a circle whose outline is mostly the ring's colour: of two, the one
        // underneath still shows half of its outline.
        private const double RingOutlineMin = 0.6, RingCentreMax = 0.5;
        private const int OutlineSamples = 24;
        private List<Blob> IconRings(Blob b, byte[] mask, int w, int h)
        {
            if (Math.Min(b.Width, b.Height) < _diam * 0.66f || Math.Max(b.Width, b.Height) > _diam * 5) return [];
            byte value = b.Teal ? (byte)1 : (byte)2;
            int step = Math.Max(1, _diam / 12), inset = (int)(_diam * 0.4f);
            var found = new List<(double score, Blob b)>();
            for (int y = b.MinY + inset; y <= b.MaxY - inset; y += step)
            for (int x = b.MinX + inset; x <= b.MaxX - inset; x += step)
            {
                double outline = OutlineShare(mask, w, h, x, y, value);
                if (outline < RingOutlineMin) continue;
                double centre = Annulus(mask, w, h, x, y, _diam * 0.55, value).CenterTeal;
                if (centre <= RingCentreMax) found.Add((outline - centre, b with { Cx = x, Cy = y }));
            }
            // closer than a quarter of an icon is the same ring, or two that one position covers
            var rings = new List<Blob>();
            foreach (var (_, c) in found.OrderByDescending(f => f.score))
                if (rings.All(k => Dist(k.Cx, k.Cy, c.Cx, c.Cy) > _diam * 0.25f)) rings.Add(c);
            return rings;
        }

        // An enemy icon under an ally's (League draws allies on top) with only a sliver of its red ring left: still drawn, so
        // still an icon, with no time limit. From LoLProxChat (camera-hearing.ts coveredEnemies / redOnOutline, f78993a),
        // which counts red pixels on the outline where the icon last was. Stricter here, so that minions or a turret beside
        // the ally do not pass: some icon-sized circle must be red nearly all along the part the allies leave uncovered, over
        // a quarter turn at least, and not red just outside. In synthetic scenes that takes centres 2 px apart (110 units on
        // a 273 px minimap); closer, the ring hardly shows and the 3 s of a vanished icon apply.
        private const double SliverSpan = 0.25, SliverRed = 0.85, SliverSpill = 0.25, SliverMargin = 0.5;
        private Blob? Sliver(Blob ally, List<Blob> allies, byte[] mask, int w, int h)
        {
            const int Rays = 48;
            float single = _diam * 1.2f;
            // the dilated outer edge of an icon, as the ally's own ring shows it
            double r = ally.Width <= single && ally.Height <= single ? (Math.Max(ally.Width, ally.Height) - 1) / 2.0 : _diam / 2.0 + 0.5;
            int reach = (int)(_diam * 0.4f), near = (int)r + reach, reds = 0;
            for (int y = -near; y <= near; y++)
            for (int x = -near; x <= near; x++)
                if (Red(ally.Cx + x, ally.Cy + y)) reds++;
            if (reds < Rays * SliverSpan) return null; // cheap test first: CPU

            (double score, int x, int y)? best = null;
            for (int dy = -reach; dy <= reach; dy++)
            for (int dx = -reach; dx <= reach; dx++)
            {
                if (dx * dx + dy * dy > reach * reach) continue;
                double cx = ally.Cx + dx, cy = ally.Cy + dy;
                int shown = 0, red = 0, spill = 0;
                for (int k = 0; k < Rays; k++)
                {
                    double cos = Math.Cos(2 * Math.PI * k / Rays), sin = Math.Sin(2 * Math.PI * k / Rays);
                    double px = cx + r * cos, py = cy + r * sin;
                    if (allies.Any(a => (a.Cx - px) * (a.Cx - px) + (a.Cy - py) * (a.Cy - py) < (r + SliverMargin) * (r + SliverMargin))) continue;
                    shown++;
                    if (Red(px, py) || Red(px - cos, py - sin)) red++;
                    if (Red(px + 2 * cos, py + 2 * sin)) spill++;
                }
                if (shown < Rays * SliverSpan || red < shown * SliverRed || spill > shown * SliverSpill) continue;
                double score = red - spill;
                if (best == null || score > best.Value.score) best = (score, (int)cx, (int)cy);
            }
            return best is { } b ? ally with { Teal = false, Cx = b.x, Cy = b.y } : null;

            bool Red(double x, double y)
            {
                int ix = (int)Math.Round(x), iy = (int)Math.Round(y);
                return ix >= 0 && iy >= 0 && ix < w && iy < h && mask[iy * w + ix] == 2;
            }
        }

        // Share of the directions round (cx, cy) in which `value` shows where an icon's ring would be
        private double OutlineShare(byte[] mask, int w, int h, int cx, int cy, byte value)
        {
            int hits = 0;
            for (int k = 0; k < OutlineSamples; k++)
            {
                double cos = Math.Cos(2 * Math.PI * k / OutlineSamples), sin = Math.Sin(2 * Math.PI * k / OutlineSamples);
                for (double d = _diam * 0.44; d <= _diam * 0.56; d++)
                {
                    int x = cx + (int)Math.Round(d * cos), y = cy + (int)Math.Round(d * sin);
                    if (x < 0 || y < 0 || x >= w || y >= h || mask[y * w + x] != value) continue;
                    hits++;
                    break;
                }
            }
            return hits / (double)OutlineSamples;
        }

        // One colour all over: PrintWindow gave nothing to read
        private static bool IsBlank(byte[] rgba)
        {
            for (int i = 4; i < rgba.Length; i++) if (rgba[i] != rgba[i - 4]) return false;
            return true;
        }

        private static List<Blob> FindIcons(byte[] mask, int w, int h, int iconDiam, List<Blob> blobs)
        {
            // Floor 0.66, not tracking.ts's 0.6: on real captures ally turret markers measure 0.61 of an icon (19/31 px)
            // and passed as icons; the smallest real champion icon was 0.71 (22/31, cut by an edge or an enemy icon)
            float minSz = iconDiam * 0.66f, maxSz = iconDiam * 1.6f;
            var icons = new List<Blob>();
            foreach (var b in blobs)
            {
                if (!IsIconSized(b, minSz, maxSz))
                {
                    if (b.Teal && (b.Width > maxSz || b.Height > maxSz)) icons.AddRange(RingsInside(b, mask, w, h, iconDiam));
                    continue;
                }
                var icon = b;
                // Too filled for a bare ring: an icon all the same when a round ring runs round teal art (Gwen)
                if (b.FillRatio > 0.40f)
                {
                    if (FilledIconRing(b, mask, w, h) is not { } c) continue;
                    icon = b with { Cx = c.cx, Cy = c.cy };
                }
                // The ring has to be there and the centre not teal right through (rejects turrets, minion clumps)
                var cx = (b.MinX + b.MaxX) / 2.0; var cy = (b.MinY + b.MaxY) / 2.0;
                var ann = Annulus(mask, w, h, cx, cy, (b.Width + b.Height) / 4.0, b.Teal ? (byte)1 : (byte)2);
                if (ann.RingTeal < RingMin || ann.Score < AnnulusMin) continue;
                icons.Add(icon);
            }
            return icons;
        }

        // The icon ring inside a teal blob too big for one icon: ours touching a turret marker or a minion line (#39, 18/12 capture: Zed merged with mid's minions at 03:24 and with base turrets at 23:58 / 27:36
        // was not an icon at all, so the scan took a teammate). Not in tracking.ts, which follows such blobs only
        // once locked (stackStep). An icon-sized circle whose ring band is mostly teal and whose centre is not.
        internal const double MergedRingMin = 0.5, MergedCentreMax = 0.25;
        private static List<Blob> RingsInside(Blob b, byte[] mask, int w, int h, int iconDiam)
        {
            if (b.Width > iconDiam * 3.2f || b.Height > iconDiam * 3.2f) return [];
            double r = iconDiam * 0.55; // a dilated ring measures ~1.1 icon across
            var found = new List<(double score, double ring, int x, int y)>();
            for (int y = (int)(b.MinY + r * 0.8); y <= b.MaxY - r * 0.8; y++)
            for (int x = (int)(b.MinX + r * 0.8); x <= b.MaxX - r * 0.8; x++)
            {
                if (!RingAtCompass(mask, w, h, x, y, r * 0.87)) continue; // cheap test first: CPU
                var a = Annulus(mask, w, h, x, y, r);
                if (a.RingTeal >= MergedRingMin && a.CenterTeal <= MergedCentreMax) found.Add((a.Score, a.RingTeal, x, y));
            }
            if (found.Count == 0) return [];
            var best = found.MaxBy(f => f.score);
            // two rings: teammates merged, which stackStep follows; only one icon with something that is not an icon here
            if (found.Any(f => Dist(f.x, f.y, best.x, best.y) >= iconDiam * 0.5f)) return [];
            // the merged blob's box, so what it merged with (a recall's glow) is not read as a movement path;
            // the pixels of a ring alone (band 0.70r-1.05r)
            return [b with { Cx = best.x, Cy = best.y, Pixels = (int)(best.ring * Math.PI * (1.05 * 1.05 - 0.70 * 0.70) * r * r) }];
        }

        // Teal at 6 of the 8 compass points at radius d, the centre not teal
        private static bool RingAtCompass(byte[] mask, int w, int h, int cx, int cy, double d)
        {
            if (mask[cy * w + cx] == 1) return false;
            int hits = 0;
            for (int k = 0; k < 8; k++)
            {
                int x = cx + (int)Math.Round(d * Math.Cos(k * Math.PI / 4)), y = cy + (int)Math.Round(d * Math.Sin(k * Math.PI / 4));
                if (x >= 0 && y >= 0 && x < w && y < h && mask[y * w + x] == 1) hits++;
            }
            return hits >= 6;
        }

        // tracking.ts isIconSized: icon-sized, roughly square, enough pixels, not too sparse
        private static bool IsIconSized(Blob b, float minSz, float maxSz)
        {
            if (b.Width < minSz || b.Width > maxSz || b.Height < minSz || b.Height > maxSz) return false;
            float asp = b.Width / (float)b.Height;
            return asp >= 0.6f && asp <= 1.7f && b.Pixels >= 15 && b.FillRatio >= 0.08f;
        }

        // ── Annulus (cv-ring-annulus-detection.md, task 1.1) ──────────────────
        // Share of `value` pixels in the ring band (0.70r-1.05r) and in the centre (< 0.55r) round (cx, cy)
        public static AnnulusFeatures Annulus(byte[] mask, int w, int h, double cx, double cy, double r, byte value = 1)
        {
            double cR2 = 0.55 * r * 0.55 * r, in2 = 0.70 * r * 0.70 * r, outer = 1.05 * r, out2 = outer * outer;
            int x0 = Math.Max(0, (int)Math.Floor(cx - outer)), x1 = Math.Min(w - 1, (int)Math.Ceiling(cx + outer));
            int y0 = Math.Max(0, (int)Math.Floor(cy - outer)), y1 = Math.Min(h - 1, (int)Math.Ceiling(cy + outer));
            int cT = 0, cN = 0, rT = 0, rN = 0;
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                int on = mask[y * w + x] == value ? 1 : 0;
                if (d2 <= cR2) { cN++; cT += on; }
                else if (d2 >= in2 && d2 <= out2) { rN++; rT += on; }
            }
            return new AnnulusFeatures(rN > 0 ? rT / (double)rN : 0, cN > 0 ? cT / (double)cN : 0);
        }

        // ── Colour mask, dilation, blobs (tracking.ts classifyPixel / dilate / findBlobs) ──
        // 0 = nothing, 1 = teal (ally border), 2 = red (enemy border)
        internal static byte[] CreateMask(byte[] px, int w, int h)
        {
            var mask = new byte[w * h];
            for (int i = 0; i < w * h; i++)
            {
                int pi = i * 4;
                byte r = px[pi], g = px[pi + 1], b = px[pi + 2];
                if (r < 100 && g > 120 && b > 120 && g + b > 280) mask[i] = 1;
                else if (r > 140 && g < 100 && b < 100) mask[i] = 2;
            }
            return mask;
        }

        // Closes 1-pixel gaps in icon borders
        internal static byte[] Dilate(byte[] mask, int w, int h)
        {
            var r = (byte[])mask.Clone();
            for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                if (r[i] != 0) continue;
                byte up = mask[i - w], dn = mask[i + w], lt = mask[i - 1], rt = mask[i + 1];
                r[i] = up != 0 ? up : dn != 0 ? dn : lt != 0 ? lt : rt;
            }
            return r;
        }

        internal static List<Blob> FindBlobs(byte[] mask, int w, int h)
        {
            var visited = new bool[w * h];
            var blobs = new List<Blob>();
            var stack = new Stack<int>();
            for (int start = 0; start < w * h; start++)
            {
                if (visited[start] || mask[start] == 0) continue;
                byte target = mask[start];
                long sumX = 0, sumY = 0; int count = 0;
                int minX = w, maxX = 0, minY = h, maxY = 0;
                stack.Push(start);
                visited[start] = true;
                while (stack.Count > 0)
                {
                    int i = stack.Pop(), x = i % w, y = i / w;
                    sumX += x; sumY += y; count++;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (x > 0 && !visited[i - 1] && mask[i - 1] == target) { visited[i - 1] = true; stack.Push(i - 1); }
                    if (x < w - 1 && !visited[i + 1] && mask[i + 1] == target) { visited[i + 1] = true; stack.Push(i + 1); }
                    if (y > 0 && !visited[i - w] && mask[i - w] == target) { visited[i - w] = true; stack.Push(i - w); }
                    if (y < h - 1 && !visited[i + w] && mask[i + w] == target) { visited[i + w] = true; stack.Push(i + w); }
                }
                if (count < 10) continue;
                int area = (maxX - minX + 1) * (maxY - minY + 1);
                blobs.Add(new Blob(target == 1, count, MathF.Round(sumX / (float)count), MathF.Round(sumY / (float)count),
                    minX, maxX, minY, maxY, count / (float)area));
            }
            return blobs;
        }

        // ── Icons whose art is teal (tracking-helpers.ts filledIconRing) ─────────
        private const double FilledRingMinRoundness = 0.75, FilledRingMaxCentreTeal = 0.6, FilledRingCentre = 0.6;
        private const int RingSamples = 48, FilledRingMaxShift = 4, FilledRingFitRounds = 3;
        private const double FilledRingFitKeep = 0.7;

        // Along each of RingSamples rays from (cx, cy), the outermost `value` pixel out to maxR (r = -1: none)
        private static List<(double x, double y, double r)> OutermostAlongRays(byte[] mask, int w, int h, double cx, double cy, double maxR, byte value)
        {
            var outp = new List<(double, double, double)>(RingSamples);
            for (int k = 0; k < RingSamples; k++)
            {
                double t = 2 * Math.PI * k / RingSamples;
                (double x, double y, double r) last = (cx, cy, -1);
                for (double r = 0; r <= maxR; r += 0.5)
                {
                    int x = (int)Math.Round(cx + r * Math.Cos(t), MidpointRounding.AwayFromZero);
                    int y = (int)Math.Round(cy + r * Math.Sin(t), MidpointRounding.AwayFromZero);
                    if (x >= 0 && y >= 0 && x < w && y < h && mask[y * w + x] == value) last = (x, y, r);
                }
                outp.Add(last);
            }
            return outp;
        }

        private static (double roundness, double radius) OutlineFit(byte[] mask, int w, int h, double cx, double cy, double maxR, byte value)
        {
            var radii = OutermostAlongRays(mask, w, h, cx, cy, maxR, value).Select(p => p.r).OrderBy(r => r).ToList();
            double median = radii[radii.Count >> 1];
            return (radii.Count(r => Math.Abs(r - median) <= 1.5) / (double)RingSamples, median);
        }

        // Least-squares circle through the points (Kasa's fit): its centre, or null
        private static (double cx, double cy)? FitCircleCentre(IReadOnlyList<(double x, double y, double r)> pts)
        {
            if (pts.Count < 3) return null;
            double sxx = 0, sxy = 0, syy = 0, sx = 0, sy = 0, sz = 0, sxz = 0, syz = 0;
            foreach (var (x, y, _) in pts)
            {
                double z = x * x + y * y;
                sxx += x * x; sxy += x * y; syy += y * y; sx += x; sy += y; sz += z; sxz += x * z; syz += y * z;
            }
            static double Det3(double[] m) =>
                m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);
            var a = new[] { sxx, sxy, sx, sxy, syy, sy, sx, sy, pts.Count };
            double det = Det3(a);
            if (Math.Abs(det) < 1e-9) return null;
            double r0 = -sxz, r1 = -syz, r2 = -sz;
            double d = Det3(new[] { r0, a[1], a[2], r1, a[4], a[5], r2, a[7], a[8] }) / det;
            double e = Det3(new[] { a[0], r0, a[2], a[3], r1, a[5], a[6], r2, a[8] }) / det;
            return (-d / 2, -e / 2);
        }

        private static double DiscShare(byte[] mask, int w, int h, double cx, double cy, double r, byte value)
        {
            int n = 0, hits = 0;
            for (int y = (int)Math.Ceiling(cy - r); y <= cy + r; y++)
            for (int x = (int)Math.Ceiling(cx - r); x <= cx + r; x++)
            {
                if (x < 0 || y < 0 || x >= w || y >= h || Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) > r) continue;
                n++;
                if (mask[y * w + x] == value) hits++;
            }
            return n > 0 ? hits / (double)n : 0;
        }

        // A filled icon-sized blob that is an icon all the same: teal ends at one radius nearly all the way round
        // (fitted circle, outliers trimmed), and the centre is not all teal. Returns the ring's centre.
        private static (float cx, float cy)? FilledIconRing(Blob b, byte[] mask, int w, int h)
        {
            double cx = (b.MinX + b.MaxX) / 2.0, cy = (b.MinY + b.MaxY) / 2.0, radius = (b.Width + b.Height) / 4.0;
            byte value = b.Teal ? (byte)1 : (byte)2;
            var pts = OutermostAlongRays(mask, w, h, cx, cy, radius + FilledRingMaxShift, value).Where(p => p.r >= 0).ToList();
            var fitted = FitCircleCentre(pts);
            for (int round = 0; round < FilledRingFitRounds && fitted is { } c; round++)
            {
                var dist = pts.Select(p => Math.Sqrt((p.x - c.cx) * (p.x - c.cx) + (p.y - c.cy) * (p.y - c.cy))).ToList();
                double meanR = dist.Average();
                var kept = pts.Select((p, k) => (p, d: dist[k])).OrderBy(o => Math.Abs(o.d - meanR))
                    .Take((int)Math.Ceiling(pts.Count * FilledRingFitKeep)).Select(o => o.p).ToList();
                fitted = FitCircleCentre(kept);
            }
            if (fitted is not { } f || Math.Sqrt((f.cx - cx) * (f.cx - cx) + (f.cy - cy) * (f.cy - cy)) > FilledRingMaxShift) return null;
            var (roundness, ringR) = OutlineFit(mask, w, h, f.cx, f.cy, radius + FilledRingMaxShift, value);
            if (ringR < 0 || roundness < FilledRingMinRoundness) return null;
            if (DiscShare(mask, w, h, f.cx, f.cy, ringR * FilledRingCentre, value) > FilledRingMaxCentreTeal) return null;
            return ((float)Math.Round(f.cx), (float)Math.Round(f.cy));
        }
    }
}
