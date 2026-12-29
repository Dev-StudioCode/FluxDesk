using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace FluxDesk
{
    public class VirtualDesktopInfo
    {
        public int Index { get; set; }
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string WallpaperPath { get; set; }
        public bool IsActive { get; set; }

        public string DisplayTitle
        {
            get
            {
                if (!string.IsNullOrEmpty(Name))
                    return Name;
                return "Desktop " + (Index + 1);
            }
        }
    }

    public class VirtualDesktopService : IDisposable
    {
        private IServiceProvider10 _shell;
        private IVirtualDesktopManagerInternal _manager;
        private readonly object _lock = new object();
        private bool _disposed;

        public VirtualDesktopService()
        {
            Initialize();
        }

        private static void SafeReleaseCom(object comObj)
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }

        private void ResetConnection()
        {
            SafeReleaseCom(_manager);
            _manager = null;
            SafeReleaseCom(_shell);
            _shell = null;
        }

        private void Initialize()
        {
            ResetConnection();
            try
            {
                Type shellType = Type.GetTypeFromCLSID(Guids.CLSID_ImmersiveShell);
                _shell = (IServiceProvider10)Activator.CreateInstance(shellType);
                Guid managerGuid = typeof(IVirtualDesktopManagerInternal).GUID;
                Guid clsidVirtualDesktop = Guids.CLSID_VirtualDesktopManagerInternal;
                _manager = (IVirtualDesktopManagerInternal)_shell.QueryService(ref clsidVirtualDesktop, ref managerGuid);
            }
            catch (Exception ex)
            {
                ResetConnection();
                Console.WriteLine("Error initializing VirtualDesktopService: " + ex.Message);
            }
        }

        private T WithManager<T>(Func<IVirtualDesktopManagerInternal, T> action, T fallback)
        {
            lock (_lock)
            {
                if (_disposed) return fallback;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        if (_manager == null) Initialize();
                        if (_manager == null) return fallback;
                        return action(_manager);
                    }
                    catch (Exception ex)
                    {
                        if (attempt == 0 && Win32.IsDisconnectedComException(ex))
                        {
                            Initialize();
                            continue;
                        }
                        if (Win32.IsDisconnectedComException(ex))
                        {
                            ResetConnection();
                        }
                        Console.WriteLine("VirtualDesktopService COM error: " + ex.Message);
                        return fallback;
                    }
                }
                return fallback;
            }
        }

        public int GetDesktopCount()
        {
            return WithManager(mgr => mgr.GetCount(), 0);
        }

        private Guid GetCurrentDesktopIdCore(IVirtualDesktopManagerInternal mgr)
        {
            IVirtualDesktop current = null;
            try
            {
                current = mgr.GetCurrentDesktop();
                return current != null ? current.GetId() : Guid.Empty;
            }
            finally
            {
                SafeReleaseCom(current);
            }
        }

        public Guid GetCurrentDesktopId()
        {
            return WithManager(mgr => GetCurrentDesktopIdCore(mgr), Guid.Empty);
        }

        public List<VirtualDesktopInfo> GetAllDesktops()
        {
            return WithManager(mgr =>
            {
                var list = new List<VirtualDesktopInfo>();
                int count = mgr.GetCount();
                Guid currentId = GetCurrentDesktopIdCore(mgr);

                IObjectArray array = null;
                try
                {
                    mgr.GetDesktops(out array);
                    if (array == null) return list;

                    Guid vdGuid = typeof(IVirtualDesktop).GUID;
                    for (int i = 0; i < count; i++)
                    {
                        object obj = null;
                        try
                        {
                            array.GetAt(i, ref vdGuid, out obj);
                            IVirtualDesktop vd = obj as IVirtualDesktop;
                            if (vd != null)
                            {
                                Guid id = vd.GetId();
                                string name = vd.GetName();
                                string wp = vd.GetWallpaperPath();

                                list.Add(new VirtualDesktopInfo
                                {
                                    Index = i,
                                    Id = id,
                                    Name = name,
                                    WallpaperPath = wp,
                                    IsActive = (id == currentId)
                                });
                            }
                        }
                        finally
                        {
                            SafeReleaseCom(obj);
                        }
                    }
                }
                finally
                {
                    SafeReleaseCom(array);
                }
                return list;
            }, new List<VirtualDesktopInfo>());
        }

        public bool SetDesktopWallpaper(int index, string wallpaperPath)
        {
            return WithManager(mgr =>
            {
                int count = mgr.GetCount();
                if (index < 0 || index >= count) return false;

                IObjectArray array = null;
                object obj = null;
                try
                {
                    mgr.GetDesktops(out array);
                    if (array == null) return false;

                    Guid vdGuid = typeof(IVirtualDesktop).GUID;
                    array.GetAt(index, ref vdGuid, out obj);
                    IVirtualDesktop vd = obj as IVirtualDesktop;
                    if (vd != null)
                    {
                        mgr.SetDesktopWallpaper(vd, wallpaperPath);
                        return true;
                    }
                    return false;
                }
                finally
                {
                    SafeReleaseCom(obj);
                    SafeReleaseCom(array);
                }
            }, false);
        }

        public bool SetDesktopWallpaperByGuid(Guid desktopId, string wallpaperPath)
        {
            return WithManager(mgr =>
            {
                IVirtualDesktop vd = null;
                try
                {
                    vd = mgr.FindDesktop(ref desktopId);
                    if (vd != null)
                    {
                        mgr.SetDesktopWallpaper(vd, wallpaperPath);
                        return true;
                    }
                    return false;
                }
                finally
                {
                    SafeReleaseCom(vd);
                }
            }, false);
        }

        public void SwitchToDesktop(int index)
        {
            WithManager(mgr =>
            {
                int count = mgr.GetCount();
                if (index < 0 || index >= count) return false;

                IObjectArray array = null;
                object obj = null;
                try
                {
                    mgr.GetDesktops(out array);
                    if (array == null) return false;

                    Guid vdGuid = typeof(IVirtualDesktop).GUID;
                    array.GetAt(index, ref vdGuid, out obj);
                    IVirtualDesktop vd = obj as IVirtualDesktop;
                    if (vd != null)
                    {
                        mgr.SwitchDesktopWithAnimation(vd);
                    }
                    return true;
                }
                finally
                {
                    SafeReleaseCom(obj);
                    SafeReleaseCom(array);
                }
            }, false);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                ResetConnection();
            }
        }
    }
}
