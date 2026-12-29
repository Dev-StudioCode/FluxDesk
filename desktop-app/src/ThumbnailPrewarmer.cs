using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace FluxDesk
{
    public class ThumbnailPrewarmer : IDisposable
    {
        private const uint WTS_EXTRACT = 0x00000000;
        private const int FileIoPriorityHintInfo = 12;
        private const int IoPriorityHintLow = 1;
        private const int MinWarmWidth = 1024;
        private const int MaxWarmWidth = 2560;

        private static readonly Guid CLSID_LocalThumbnailCache = new Guid("50EF4544-AC9F-4A8E-B21B-8A26180DB13F");
        private static readonly Guid IID_IShellItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
        internal interface IShellItem
        {
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WtsThumbnailId
        {
            public ulong Lo;
            public ulong Hi;
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("F676C15D-596A-4CE2-8234-33996F445DB1")]
        internal interface IThumbnailCache
        {
            [PreserveSig]
            int GetThumbnail(
                IShellItem pShellItem,
                uint cxyRequestedThumbSize,
                uint flags,
                [MarshalAs(UnmanagedType.Interface)] out object ppvThumb,
                out uint pOutFlags,
                out WtsThumbnailId pThumbnailID);

            [PreserveSig]
            int GetThumbnailByID(
                [In] ref WtsThumbnailId thumbnailID,
                uint cxyRequestedThumbSize,
                [MarshalAs(UnmanagedType.Interface)] out object ppvThumb,
                out uint pOutFlags);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILE_IO_PRIORITY_HINT_INFO
        {
            public int PriorityHint;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            [In] ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(
            SafeFileHandle hFile,
            int FileInformationClass,
            ref FILE_IO_PRIORITY_HINT_INFO FileInformation,
            uint dwBufferSize);

        private sealed class WarmEntry
        {
            public int DesktopIndex;
            public string WallpaperPath;
        }

        private readonly object _lock = new object();
        private readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);
        private readonly Thread _worker;
        private readonly HashSet<string> _warmedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private List<WarmEntry> _pendingEntries = new List<WarmEntry>();
        private uint[] _pendingWidths = new uint[] { 1024 };
        private int _generation = 0;
        private bool _stopRequested = false;
        private bool _disposed = false;

        private int _warmedDesktopCount = 0;
        private int _totalDesktopCount = 0;
        private bool _allDesktopsWarmed = false;
        private int _lastWarmElapsedMs = 0;

        public event Action OnPrewarmUpdated;

        public ThumbnailPrewarmer()
        {
            _worker = new Thread(WorkerLoop);
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.IsBackground = true;
            _worker.Priority = ThreadPriority.BelowNormal;
            _worker.Name = "FluxDesk_Prewarm";
            _worker.Start();
        }

        public int WarmedDesktopCount
        {
            get { lock (_lock) { return _warmedDesktopCount; } }
        }

        public int TotalDesktopCount
        {
            get { lock (_lock) { return _totalDesktopCount; } }
        }

        public bool AllDesktopsWarmed
        {
            get { lock (_lock) { return _allDesktopsWarmed; } }
        }

        public int LastWarmElapsedMs
        {
            get { lock (_lock) { return _lastWarmElapsedMs; } }
        }

        public bool IsPathWarmed(string wallpaperPath)
        {
            if (string.IsNullOrEmpty(wallpaperPath)) return false;
            lock (_lock)
            {
                return _warmedPaths.Contains(wallpaperPath);
            }
        }

        public string GetStatusSummary()
        {
            lock (_lock)
            {
                if (_totalDesktopCount <= 0)
                {
                    return "Prewarm Idle";
                }
                if (_allDesktopsWarmed)
                {
                    return string.Format("All {0} Warmed ({1}ms)", _totalDesktopCount, _lastWarmElapsedMs);
                }
                return string.Format("Warming {0}/{1}", _warmedDesktopCount, _totalDesktopCount);
            }
        }

        public void Enqueue(List<VirtualDesktopInfo> desktops)
        {
            if (_disposed || desktops == null || desktops.Count == 0) return;

            int activeIndex = 0;
            for (int i = 0; i < desktops.Count; i++)
            {
                if (desktops[i].IsActive)
                {
                    activeIndex = i;
                    break;
                }
            }

            var ordered = new List<WarmEntry>(desktops.Count);
            for (int i = 0; i < desktops.Count; i++)
            {
                string wp = desktops[i].WallpaperPath;
                if (!string.IsNullOrEmpty(wp) && File.Exists(wp))
                {
                    var entry = new WarmEntry();
                    entry.DesktopIndex = i;
                    entry.WallpaperPath = wp;
                    ordered.Add(entry);
                }
            }

            if (ordered.Count == 0) return;

            // Sort closest-first from the active desktop across all virtual desktops
            int totalDesktops = desktops.Count;
            ordered.Sort(delegate(WarmEntry a, WarmEntry b)
            {
                int distA = Math.Min(Math.Abs(a.DesktopIndex - activeIndex), totalDesktops - Math.Abs(a.DesktopIndex - activeIndex));
                int distB = Math.Min(Math.Abs(b.DesktopIndex - activeIndex), totalDesktops - Math.Abs(b.DesktopIndex - activeIndex));
                int cmp = distA.CompareTo(distB);
                return cmp != 0 ? cmp : a.DesktopIndex.CompareTo(b.DesktopIndex);
            });

            uint[] widths = CollectTargetWidths();

            lock (_lock)
            {
                _pendingEntries = ordered;
                _pendingWidths = widths;
                _totalDesktopCount = ordered.Count;
                _warmedDesktopCount = 0;
                _allDesktopsWarmed = false;
                Interlocked.Increment(ref _generation);
            }

            _wakeEvent.Set();
        }

        private static uint[] CollectTargetWidths()
        {
            var widths = new List<uint>();
            try
            {
                Screen[] screens = Screen.AllScreens;
                for (int i = 0; i < screens.Length; i++)
                {
                    int w = screens[i].Bounds.Width;
                    if (w < MinWarmWidth) w = MinWarmWidth;
                    if (w > MaxWarmWidth) w = MaxWarmWidth;
                    uint uw = (uint)w;
                    if (!widths.Contains(uw))
                    {
                        widths.Add(uw);
                    }
                }
            }
            catch { }

            if (!widths.Contains((uint)MinWarmWidth))
            {
                widths.Add((uint)MinWarmWidth);
            }
            return widths.ToArray();
        }

        private void WorkerLoop()
        {
            while (true)
            {
                _wakeEvent.WaitOne();
                if (_stopRequested) break;

                List<WarmEntry> work;
                uint[] widths;
                int gen;

                lock (_lock)
                {
                    if (_stopRequested) break;
                    work = new List<WarmEntry>(_pendingEntries);
                    widths = _pendingWidths;
                    gen = Volatile.Read(ref _generation);
                }

                if (work.Count == 0) continue;

                ProcessPass(work, widths, gen);
            }
        }

        private bool IsCancelled(int expectedGen)
        {
            return _stopRequested || Volatile.Read(ref _generation) != expectedGen;
        }

        private void ProcessPass(List<WarmEntry> work, uint[] widths, int gen)
        {
            var sw = Stopwatch.StartNew();
            var completedPaths = new List<string>(work.Count);
            IThumbnailCache thumbCache = null;

            try
            {
                Type cacheType = Type.GetTypeFromCLSID(CLSID_LocalThumbnailCache, false);
                if (cacheType != null)
                {
                    thumbCache = Activator.CreateInstance(cacheType) as IThumbnailCache;
                }
            }
            catch
            {
                thumbCache = null;
            }

            try
            {
                for (int i = 0; i < work.Count; i++)
                {
                    if (IsCancelled(gen)) break;

                    string wp = work[i].WallpaperPath;
                    WarmFileIntoStandbyCache(wp, gen);
                    if (IsCancelled(gen)) break;

                    WarmTranscodedWallpaperCache(wp, gen);
                    if (IsCancelled(gen)) break;

                    if (thumbCache != null)
                    {
                        WarmShellThumbnails(thumbCache, wp, widths, gen);
                    }

                    if (!IsCancelled(gen))
                    {
                        completedPaths.Add(wp);
                        lock (_lock)
                        {
                            _warmedPaths.Add(wp);
                            _warmedDesktopCount = completedPaths.Count;
                            _allDesktopsWarmed = (_warmedDesktopCount >= work.Count);
                        }
                        NotifyUpdated();
                    }
                }
            }
            finally
            {
                if (thumbCache != null && Marshal.IsComObject(thumbCache))
                {
                    try { Marshal.ReleaseComObject(thumbCache); } catch { }
                }
            }

            sw.Stop();
            if (!IsCancelled(gen))
            {
                lock (_lock)
                {
                    _lastWarmElapsedMs = (int)sw.ElapsedMilliseconds;
                    _warmedDesktopCount = completedPaths.Count;
                    _totalDesktopCount = work.Count;
                    _allDesktopsWarmed = (completedPaths.Count >= work.Count);
                }
                NotifyUpdated();
            }
        }

        private void NotifyUpdated()
        {
            var handler = OnPrewarmUpdated;
            if (handler != null)
            {
                try { handler(); } catch { }
            }
        }

        private void WarmFileIntoStandbyCache(string path, int gen)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262144, FileOptions.SequentialScan))
                {
                    try
                    {
                        var prio = new FILE_IO_PRIORITY_HINT_INFO();
                        prio.PriorityHint = IoPriorityHintLow;
                        SetFileInformationByHandle(fs.SafeFileHandle, FileIoPriorityHintInfo, ref prio, (uint)Marshal.SizeOf(typeof(FILE_IO_PRIORITY_HINT_INFO)));
                    }
                    catch { }

                    byte[] buffer = new byte[262144];
                    while (!IsCancelled(gen) && fs.Read(buffer, 0, buffer.Length) > 0)
                    {
                    }
                }
            }
            catch { }
        }

        private void WarmTranscodedWallpaperCache(string wallpaperPath, int gen)
        {
            try
            {
                string themesDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Themes");

                string[] candidateDirs = new string[]
                {
                    Path.Combine(themesDir, "TranscodedWallpaperCache"),
                    Path.Combine(themesDir, "CachedFiles")
                };

                string fileNameOnly = Path.GetFileName(wallpaperPath);
                for (int d = 0; d < candidateDirs.Length; d++)
                {
                    if (IsCancelled(gen)) return;
                    string dir = candidateDirs[d];
                    if (!Directory.Exists(dir)) continue;

                    string[] metas = Directory.GetFiles(dir, "*.meta");
                    for (int m = 0; m < metas.Length; m++)
                    {
                        if (IsCancelled(gen)) return;
                        if (MetaMatchesWallpaper(metas[m], wallpaperPath, fileNameOnly))
                        {
                            string basePath = Path.ChangeExtension(metas[m], null);
                            if (File.Exists(basePath))
                            {
                                WarmFileIntoStandbyCache(basePath, gen);
                            }
                            string jpgPath = basePath + ".jpg";
                            if (File.Exists(jpgPath))
                            {
                                WarmFileIntoStandbyCache(jpgPath, gen);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static bool MetaMatchesWallpaper(string metaPath, string fullPath, string fileName)
        {
            try
            {
                byte[] raw = File.ReadAllBytes(metaPath);
                if (raw.Length == 0 || raw.Length > 65536) return false;

                string textUtf16 = Encoding.Unicode.GetString(raw);
                if (textUtf16.IndexOf(fullPath, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (!string.IsNullOrEmpty(fileName) && textUtf16.IndexOf(fileName, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }

                string textUtf8 = Encoding.UTF8.GetString(raw);
                if (textUtf8.IndexOf(fullPath, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (!string.IsNullOrEmpty(fileName) && textUtf8.IndexOf(fileName, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }
            }
            catch { }
            return false;
        }

        private void WarmShellThumbnails(IThumbnailCache thumbCache, string wallpaperPath, uint[] widths, int gen)
        {
            IShellItem item = null;
            try
            {
                Guid iid = IID_IShellItem;
                int hr = SHCreateItemFromParsingName(wallpaperPath, IntPtr.Zero, ref iid, out item);
                if (hr != 0 || item == null) return;

                for (int i = 0; i < widths.Length; i++)
                {
                    if (IsCancelled(gen)) break;

                    object thumbObj = null;
                    uint outFlags;
                    WtsThumbnailId thumbId;
                    try
                    {
                        thumbCache.GetThumbnail(item, widths[i], WTS_EXTRACT, out thumbObj, out outFlags, out thumbId);
                    }
                    catch { }
                    finally
                    {
                        if (thumbObj != null && Marshal.IsComObject(thumbObj))
                        {
                            try { Marshal.ReleaseComObject(thumbObj); } catch { }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (item != null && Marshal.IsComObject(item))
                {
                    try { Marshal.ReleaseComObject(item); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stopRequested = true;
            Interlocked.Increment(ref _generation);
            _wakeEvent.Set();
            try
            {
                if (_worker != null && _worker.IsAlive)
                {
                    _worker.Join(1500);
                }
            }
            catch { }
            _wakeEvent.Dispose();
        }
    }
}
