using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;

namespace FluxDesk
{
    public class WallpaperRotator : IDisposable
    {
        private readonly VirtualDesktopService _vdService;
        private readonly AppConfig _config;
        private readonly ThumbnailPrewarmer _prewarmer = new ThumbnailPrewarmer();
        private readonly List<string> _images = new List<string>();
        private readonly HashSet<string> _runtimeSetGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _seenDesktopGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _cycledWallpapers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Random _rand = new Random();
        private readonly DispatcherTimer _timer = new DispatcherTimer();
        private int _currentIndex = 0;
        private int _secondsRemaining = 0;

        public event Action OnRotated;
        public event Action<int> OnTimerTick; // sends seconds remaining

        public WallpaperRotator(VirtualDesktopService vdService, AppConfig config)
        {
            _vdService = vdService;
            _config = config;

            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += Timer_Tick;

            ScanImages();
            ResetTimer();
        }

        public string CurrentFolder
        {
            get { return _config.WallpaperFolder; }
        }

        public int ImageCount
        {
            get { return _images.Count; }
        }

        public int SecondsRemaining
        {
            get { return _secondsRemaining; }
        }

        public ThumbnailPrewarmer Prewarmer
        {
            get { return _prewarmer; }
        }

        public void PrewarmAllDesktops()
        {
            var desktops = _vdService.GetAllDesktops();
            _prewarmer.Enqueue(desktops);
        }

        public void Dispose()
        {
            Stop();
            _prewarmer.Dispose();
        }

        public void ScanImages()
        {
            _images.Clear();
            if (!string.IsNullOrEmpty(_config.WallpaperFolder) && Directory.Exists(_config.WallpaperFolder))
            {
                string[] extensions = new string[] { "*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp" };
                foreach (string ext in extensions)
                {
                    try
                    {
                        string[] files = Directory.GetFiles(_config.WallpaperFolder, ext, SearchOption.AllDirectories);
                        _images.AddRange(files);
                    }
                    catch { }
                }
            }

            // Remove duplicate paths
            var distinct = _images.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _images.Clear();
            _images.AddRange(distinct);

            if (_config.Shuffle && _images.Count > 1)
            {
                ShuffleList(_images);
            }
            _currentIndex = 0;
        }

        private void ShuffleList(List<string> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int k = _rand.Next(i + 1);
                string temp = list[k];
                list[k] = list[i];
                list[i] = temp;
            }
        }

        public void SetFolder(string folder)
        {
            _config.WallpaperFolder = folder;
            ConfigManager.Save(_config);
            ScanImages();
            RotateAll();
        }

        public void SetInterval(int minutes)
        {
            _config.IntervalMinutes = minutes;
            ConfigManager.Save(_config);
            ResetTimer();
        }

        public void SetShuffle(bool shuffle)
        {
            _config.Shuffle = shuffle;
            ConfigManager.Save(_config);
            if (shuffle && _images.Count > 1)
            {
                ShuffleList(_images);
            }
        }

        public void SetRestoreOriginalOnExit(bool restore)
        {
            _config.RestoreOriginalOnExit = restore;
            ConfigManager.Save(_config);
        }

        public void BackupOriginalWallpapers()
        {
            if (_config.OriginalDesktopWallpapers == null)
            {
                _config.OriginalDesktopWallpapers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            bool changed = false;
            var desktops = _vdService.GetAllDesktops();

            foreach (var d in desktops)
            {
                string key = d.Id.ToString("D");
                if (!_config.OriginalDesktopWallpapers.ContainsKey(key) &&
                    !string.IsNullOrEmpty(d.WallpaperPath) &&
                    File.Exists(d.WallpaperPath))
                {
                    _config.OriginalDesktopWallpapers[key] = d.WallpaperPath;
                    changed = true;
                }

                if (string.IsNullOrEmpty(_config.BaselineWallpaper) &&
                    d.IsActive &&
                    !string.IsNullOrEmpty(d.WallpaperPath) &&
                    File.Exists(d.WallpaperPath))
                {
                    _config.BaselineWallpaper = d.WallpaperPath;
                    changed = true;
                }
            }

            if (string.IsNullOrEmpty(_config.BaselineWallpaper))
            {
                var sb = new System.Text.StringBuilder(512);
                if (Win32.SystemParametersInfo(Win32.SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
                {
                    string sysWallpaper = sb.ToString();
                    if (!string.IsNullOrEmpty(sysWallpaper) && File.Exists(sysWallpaper))
                    {
                        _config.BaselineWallpaper = sysWallpaper;
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                ConfigManager.Save(_config);
            }
        }

        public void RestoreOriginalWallpapersOnExit()
        {
            try
            {
                if (_config.RestoreOriginalOnExit && _config.OriginalDesktopWallpapers != null)
                {
                    var desktops = _vdService.GetAllDesktops();
                    foreach (var d in desktops)
                    {
                        string key = d.Id.ToString("D");
                        string origPath;
                        if (_config.OriginalDesktopWallpapers.TryGetValue(key, out origPath) &&
                            !string.IsNullOrEmpty(origPath) &&
                            File.Exists(origPath))
                        {
                            _vdService.SetDesktopWallpaperByGuid(d.Id, origPath);
                        }
                        else if (_runtimeSetGuids.Contains(key) &&
                                 !string.IsNullOrEmpty(_config.BaselineWallpaper) &&
                                 File.Exists(_config.BaselineWallpaper))
                        {
                            _vdService.SetDesktopWallpaperByGuid(d.Id, _config.BaselineWallpaper);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (_config.OriginalDesktopWallpapers != null)
                {
                    _config.OriginalDesktopWallpapers.Clear();
                }
                _config.BaselineWallpaper = "";
                _runtimeSetGuids.Clear();
                ConfigManager.Save(_config);
            }
        }

        public void Start()
        {
            ResetTimer();
            _timer.Start();
        }

        public void Stop()
        {
            _timer.Stop();
        }

        public void ResetTimer()
        {
            if (_config.IntervalMinutes > 0)
            {
                _secondsRemaining = _config.IntervalMinutes * 60;
                if (!_timer.IsEnabled) _timer.Start();
            }
            else
            {
                _secondsRemaining = 0;
                _timer.Stop();
            }
        }

        private void Timer_Tick(object sender, EventArgs e)
        {
            if (_config.IntervalMinutes <= 0) return;

            _secondsRemaining--;
            if (OnTimerTick != null)
            {
                OnTimerTick(_secondsRemaining);
            }

            if (_secondsRemaining <= 0)
            {
                RotateAll();
                ResetTimer();
            }
        }

        public string GetOverrideForIndex(int desktopIndex)
        {
            if (_config.DesktopOverrides == null || desktopIndex < 0 || desktopIndex >= _config.DesktopOverrides.Length)
            {
                return null;
            }
            string clean = ConfigManager.NormalizeWallpaperPath(_config.DesktopOverrides[desktopIndex]);
            if (!string.IsNullOrEmpty(clean) && File.Exists(clean))
            {
                return clean;
            }
            return null;
        }

        public bool HasOverride(int desktopIndex)
        {
            return GetOverrideForIndex(desktopIndex) != null;
        }

        public void SetDesktopOverride(int desktopIndex, string filePath)
        {
            if (desktopIndex < 0 || desktopIndex >= AppConfig.MaxOverrideSlots) return;
            if (_config.DesktopOverrides == null || _config.DesktopOverrides.Length != AppConfig.MaxOverrideSlots)
            {
                ConfigManager.NormalizeDesktopOverrides(_config);
            }

            string clean = ConfigManager.NormalizeWallpaperPath(filePath);
            _config.DesktopOverrides[desktopIndex] = (!string.IsNullOrEmpty(clean) && File.Exists(clean)) ? clean : "";
            ConfigManager.Save(_config);

            var desktops = _vdService.GetAllDesktops();
            if (desktopIndex < desktops.Count)
            {
                _seenDesktopGuids.Add(desktops[desktopIndex].Id.ToString("D"));
                if (!string.IsNullOrEmpty(_config.DesktopOverrides[desktopIndex]))
                {
                    if (_vdService.SetDesktopWallpaper(desktopIndex, _config.DesktopOverrides[desktopIndex]))
                    {
                        _runtimeSetGuids.Add(desktops[desktopIndex].Id.ToString("D"));
                    }
                    PrewarmAllDesktops();
                }
                else
                {
                    NextForDesktop(desktopIndex);
                    return;
                }
            }

            if (OnRotated != null)
            {
                OnRotated();
            }
        }

        private HashSet<string> BuildOverrideSet()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < AppConfig.MaxOverrideSlots; i++)
            {
                string ov = GetOverrideForIndex(i);
                if (!string.IsNullOrEmpty(ov))
                {
                    set.Add(ov);
                }
            }
            return set;
        }

        private List<string> GetEffectiveFolderPool()
        {
            var overrideSet = BuildOverrideSet();
            if (overrideSet.Count == 0)
            {
                return _images;
            }

            var pool = _images.Where(p => !overrideSet.Contains(p)).ToList();
            return pool.Count > 0 ? pool : _images;
        }

        public void RotateAll()
        {
            var desktops = _vdService.GetAllDesktops();
            int desktopCount = desktops.Count;
            if (desktopCount == 0) return;

            var pool = GetEffectiveFolderPool();
            List<string> selectedImages = new List<string>(desktopCount);

            for (int i = 0; i < desktopCount; i++)
            {
                string ov = GetOverrideForIndex(i);
                if (!string.IsNullOrEmpty(ov))
                {
                    selectedImages.Add(ov);
                    continue;
                }

                if (pool.Count == 0)
                {
                    selectedImages.Add(null);
                    continue;
                }

                string img = pool[_currentIndex % pool.Count];
                int attempts = 0;
                while (selectedImages.Contains(img) && attempts < pool.Count)
                {
                    _currentIndex++;
                    img = pool[_currentIndex % pool.Count];
                    attempts++;
                }

                selectedImages.Add(img);
                _currentIndex++;
                if (_currentIndex >= _images.Count)
                {
                    _currentIndex = 0;
                    if (_config.Shuffle && _images.Count > 1)
                    {
                        ShuffleList(_images);
                        pool = GetEffectiveFolderPool();
                    }
                }
            }

            for (int i = 0; i < desktopCount; i++)
            {
                string target = selectedImages[i];
                _seenDesktopGuids.Add(desktops[i].Id.ToString("D"));
                if (!string.IsNullOrEmpty(target) && _vdService.SetDesktopWallpaper(i, target))
                {
                    _runtimeSetGuids.Add(desktops[i].Id.ToString("D"));
                }
            }

            PrewarmAllDesktops();

            if (OnRotated != null)
            {
                OnRotated();
            }
        }

        public void NextForDesktop(int desktopIndex)
        {
            var desktops = _vdService.GetAllDesktops();
            if (desktopIndex < 0 || desktopIndex >= desktops.Count) return;

            string ov = GetOverrideForIndex(desktopIndex);
            if (!string.IsNullOrEmpty(ov))
            {
                if (_vdService.SetDesktopWallpaper(desktopIndex, ov))
                {
                    _runtimeSetGuids.Add(desktops[desktopIndex].Id.ToString("D"));
                }
                _seenDesktopGuids.Add(desktops[desktopIndex].Id.ToString("D"));
                PrewarmAllDesktops();
                if (OnRotated != null)
                {
                    OnRotated();
                }
                return;
            }

            var pool = GetEffectiveFolderPool();
            if (pool.Count == 0) return;

            var used = new HashSet<string>(desktops.Select(d => d.WallpaperPath).Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);

            string chosen = null;
            for (int attempt = 0; attempt < pool.Count; attempt++)
            {
                int idx = _rand.Next(pool.Count);
                string candidate = pool[idx];
                if (!used.Contains(candidate))
                {
                    chosen = candidate;
                    break;
                }
            }

            if (string.IsNullOrEmpty(chosen))
            {
                chosen = pool[_rand.Next(pool.Count)];
            }

            _seenDesktopGuids.Add(desktops[desktopIndex].Id.ToString("D"));
            if (_vdService.SetDesktopWallpaper(desktopIndex, chosen))
            {
                _runtimeSetGuids.Add(desktops[desktopIndex].Id.ToString("D"));
            }

            PrewarmAllDesktops();

            if (OnRotated != null)
            {
                OnRotated();
            }
        }

        public void EnsureAllDesktopsAssigned()
        {
            BackupOriginalWallpapers();
            var desktops = _vdService.GetAllDesktops();
            if (desktops.Count == 0) return;

            var overrideSet = BuildOverrideSet();
            var pool = GetEffectiveFolderPool();
            bool modified = false;

            for (int i = 0; i < desktops.Count; i++)
            {
                string guidKey = desktops[i].Id.ToString("D");
                bool isNewDesktop = !_seenDesktopGuids.Contains(guidKey);
                string ov = GetOverrideForIndex(i);
                string currentWp = desktops[i].WallpaperPath;

                if (!string.IsNullOrEmpty(ov))
                {
                    if (!string.Equals(currentWp, ov, StringComparison.OrdinalIgnoreCase))
                    {
                        if (_vdService.SetDesktopWallpaper(i, ov))
                        {
                            _runtimeSetGuids.Add(guidKey);
                            modified = true;
                        }
                    }
                    _seenDesktopGuids.Add(guidKey);
                    continue;
                }

                // Revert Windows cloned override wallpaper when a new desktop is created
                bool clonedOverride = isNewDesktop && !string.IsNullOrEmpty(currentWp) && overrideSet.Contains(currentWp);
                bool missingOrInvalid = string.IsNullOrEmpty(currentWp) || !File.Exists(currentWp);

                if ((clonedOverride || missingOrInvalid) && pool.Count > 0)
                {
                    var used = new HashSet<string>(desktops.Select(d => d.WallpaperPath).Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
                    string chosen = null;
                    for (int attempt = 0; attempt < pool.Count; attempt++)
                    {
                        string candidate = pool[_rand.Next(pool.Count)];
                        if (!used.Contains(candidate))
                        {
                            chosen = candidate;
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(chosen))
                    {
                        chosen = pool[_rand.Next(pool.Count)];
                    }

                    if (_vdService.SetDesktopWallpaper(i, chosen))
                    {
                        desktops[i].WallpaperPath = chosen;
                        _runtimeSetGuids.Add(guidKey);
                        modified = true;
                    }
                }

                _seenDesktopGuids.Add(guidKey);
            }

            if (modified)
            {
                PrewarmAllDesktops();
                if (OnRotated != null)
                {
                    OnRotated();
                }
            }
        }

        public bool CycleActiveDesktopWallpaper()
        {
            var desktops = _vdService.GetAllDesktops();
            if (desktops.Count == 0) return false;

            int activeIndex = 0;
            for (int i = 0; i < desktops.Count; i++)
            {
                if (desktops[i].IsActive)
                {
                    activeIndex = i;
                    break;
                }
            }

            if (!string.IsNullOrEmpty(GetOverrideForIndex(activeIndex)))
            {
                return false;
            }

            var pool = GetEffectiveFolderPool();
            if (pool.Count == 0) return false;

            // Reserve wallpapers currently displayed on other desktops and already cycled entries
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < desktops.Count; i++)
            {
                if (!string.IsNullOrEmpty(desktops[i].WallpaperPath))
                {
                    excluded.Add(desktops[i].WallpaperPath);
                }
            }
            foreach (string cycled in _cycledWallpapers)
            {
                excluded.Add(cycled);
            }

            var candidates = pool.Where(p => !excluded.Contains(p)).ToList();
            if (candidates.Count == 0)
            {
                // Start a fresh cycle round, reserving only wallpapers currently shown on desktops
                _cycledWallpapers.Clear();
                excluded.Clear();
                for (int i = 0; i < desktops.Count; i++)
                {
                    if (!string.IsNullOrEmpty(desktops[i].WallpaperPath))
                    {
                        excluded.Add(desktops[i].WallpaperPath);
                    }
                }
                candidates = pool.Where(p => !excluded.Contains(p)).ToList();
                if (candidates.Count == 0)
                {
                    candidates = pool;
                }
            }

            string chosen = candidates[_rand.Next(candidates.Count)];
            string guidKey = desktops[activeIndex].Id.ToString("D");
            _seenDesktopGuids.Add(guidKey);

            if (_vdService.SetDesktopWallpaper(activeIndex, chosen))
            {
                _runtimeSetGuids.Add(guidKey);
                _cycledWallpapers.Add(chosen);
                PrewarmAllDesktops();
                if (OnRotated != null)
                {
                    OnRotated();
                }
                return true;
            }

            return false;
        }

        public void RefreshFolderAndReassign()
        {
            _cycledWallpapers.Clear();
            ScanImages();
            EnsureAllDesktopsAssigned();
            PrewarmAllDesktops();
            if (OnRotated != null)
            {
                OnRotated();
            }
        }
    }
}
