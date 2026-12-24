using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LoLProximityChat.Core.Services
{
    public static class ProcessPath
    {
        private const uint QueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref uint size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

        // The exe's path, null when refused. Unlike Process.MainModule, reads nothing in the process (docs/compliance.md)
        public static string? Of(Process process)
        {
            var handle = OpenProcess(QueryLimitedInformation, false, process.Id);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var path = new StringBuilder(1024);
                uint size = (uint)path.Capacity;
                return QueryFullProcessImageNameW(handle, 0, path, ref size) ? path.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }
    }
}
