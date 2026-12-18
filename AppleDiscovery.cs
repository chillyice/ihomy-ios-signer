using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace IhomySigner
{
    // Windows 偶尔在手机休眠后清掉网络设备。短暂订阅已配对设备，让 Apple 服务重新发现。
    // 原生 DLL 只在本程序的限时子进程加载。没有驱动、超时或接口变化时仍可用原检测流程。
    internal static class AppleDiscovery
    {
        public const string Switch = "--discover-wifi";

        public static void Pulse()
        {
            string exe = typeof(AppleDiscovery).Assembly.Location;
            if (!string.Equals(Path.GetFileName(exe),"ihomy-ios-signer.exe",StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                using (var child = Process.Start(new ProcessStartInfo(exe, Switch) {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Environment.SystemDirectory
                }))
                {
                    if (child != null && !child.WaitForExit(5500)) child.Kill();
                }
            }
            catch { } // 发现失败不改变系统服务、信任关系和账号状态。
        }

        // 以下代码只在 --discover-wifi 子进程执行，不读取管理器配置。
        public static int Run()
        {
            try
            {
                if (!Environment.Is64BitProcess) return 1;
                string apple = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "Apple");
                string support = Path.Combine(apple,"Apple Application Support");
                string mobile = Path.Combine(apple,"Mobile Device Support");
                if (!Directory.Exists(support) || !Directory.Exists(mobile)) return 1;
                // 只允许这两个系统级安装目录和 System32 中的依赖。
                if (AddDllDirectory(support)==IntPtr.Zero || AddDllDirectory(mobile)==IntPtr.Zero) return 1;
                const uint safeSearch = 0x100 | 0x400 | 0x800;
                var cf=LoadLibraryExW(Path.Combine(support,"CoreFoundation.dll"),IntPtr.Zero,safeSearch);
                var md=LoadLibraryExW(Path.Combine(mobile,"MobileDevice.dll"),IntPtr.Zero,safeSearch);
                if (cf==IntPtr.Zero || md==IntPtr.Zero) return 1;

                var create=Function<MakeData>(cf,"CFDataCreate");
                var parse=Function<MakeOptions>(cf,"CFPropertyListCreateFromXMLData");
                var loop=Function<RunLoop>(cf,"CFRunLoopRunInMode");
                var release=Function<Release>(cf,"CFRelease");
                var subscribe=Function<Subscribe>(md,"AMDeviceNotificationSubscribeWithOptions");
                var unsubscribe=Function<Unsubscribe>(md,"AMDeviceNotificationUnsubscribe");
                var modeAddress=GetProcAddress(cf,"kCFRunLoopDefaultMode");
                if (modeAddress==IntPtr.Zero) return 1;
                var mode=Marshal.ReadIntPtr(modeAddress);
                if (mode==IntPtr.Zero) return 1;

                var xml=Encoding.UTF8.GetBytes("<plist version=\"1.0\"><dict>"+
                    "<key>NotificationOptionSearchForPairedDevices</key><true/>"+
                    "<key>NotificationOptionSearchForPairedDevicesViaDirectConnectionsOnly</key><false/>"+
                    "<key>NotificationOptionEnableUSBMux</key><true/></dict></plist>");
                var data=create(IntPtr.Zero, xml, xml.Length);
                if (data==IntPtr.Zero) return 1;
                var options=parse(IntPtr.Zero,data,0,IntPtr.Zero);
                release(data);
                if (options==IntPtr.Zero) return 1;
                Callback ignore=(info,ctx)=>{ };
                try
                {
                    IntPtr token;
                    if (subscribe(ignore,0,0,IntPtr.Zero,out token,options)!=0 || token==IntPtr.Zero) return 1;
                    try { loop(mode,3.0,0); }
                    finally { unsubscribe(token); }
                    return 0;
                }
                finally { release(options); GC.KeepAlive(ignore); }
            }
            catch { return 1; }
        }

        static T Function<T>(IntPtr dll,string name) where T:class
        {
            var addr = GetProcAddress(dll,name);
            if (addr==IntPtr.Zero) throw new EntryPointNotFoundException();
            return (T)(object)Marshal.GetDelegateForFunctionPointer(addr,typeof(T));
        }

        // x64 Windows 使用统一的本机调用约定。
        delegate IntPtr MakeData(IntPtr alloc, byte[] bytes, int length);
        delegate IntPtr MakeOptions(IntPtr alloc, IntPtr data, int flags, IntPtr error);
        delegate void Release(IntPtr value);
        delegate int RunLoop(IntPtr mode, double seconds, byte once);
        delegate void Callback(IntPtr info, IntPtr ctx);
        delegate int Subscribe(Callback callback, int unused1, int unused2, IntPtr context, out IntPtr token, IntPtr options);
        delegate int Unsubscribe(IntPtr token);

        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        static extern IntPtr AddDllDirectory(string directory);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", CharSet=CharSet.Ansi, ExactSpelling=true)]
        static extern IntPtr GetProcAddress(IntPtr dll, string name);
    }
}
