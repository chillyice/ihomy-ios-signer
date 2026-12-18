using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace IhomySigner
{
    // Windows 的网络设备可能只提供带接口作用域的 IPv6 链路本地地址。
    // 仅从 Apple 服务已列出的、已绑定设备出发。Bonjour 仅用于补足同一主机的 IPv4。
    internal static class WifiResolver
    {
        const string Service = "_apple-mobdev2._tcp";
        const string Suffix = "." + Service + ".local.";
        const int Limit = 5000;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        static int busy;

        public static string Resolve(IEnumerable<string> allowedUdids)
        {
            if (allowedUdids == null || Interlocked.CompareExchange(ref busy, 1, 0) != 0) return "";
            try
            {
                var job = Task.Run(() =>
                {
                    try
                    {
                        var ids = new HashSet<string>(allowedUdids.Take(128).Where(ValidId), StringComparer.OrdinalIgnoreCase);
                        if (ids.Count == 0) return "";
                        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var targets = Parse(ListDevices(), ids, present);
                        if (!ids.IsSubsetOf(present))
                        {
                            AppleDiscovery.Pulse();
                            targets = Parse(ListDevices(), ids);
                        }
                        var clock = Stopwatch.StartNew();
                        if (targets.Count == 0) return "";
                        var tasks = targets.Select(t => Task.Run(() => Lookup(t, clock))).ToArray();
                        Task.WaitAll(tasks);
                        return Results(tasks.Select(t => t.Result));
                    }
                    catch { return ""; }
                    finally { Interlocked.Exchange(ref busy, 0); }
                });
                return job.Wait(Limit + 9000) ? job.Result : "";
            }
            catch { return ""; }
        }

        internal static string Results(IEnumerable<string> lines)
        {
            // 一个 UDID 若有互相矛盾的地址，不按先后次序猜测使用哪一个。
            return string.Join("\n", lines.Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .GroupBy(s => s.Split(' ')[0], StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() == 1).Select(group => group.First()));
        }

        static bool ValidId(string id)
        {
            return id != null && Regex.IsMatch(id, @"\A(?:[a-fA-F0-9]{8}-[a-fA-F0-9]{16}|[a-fA-F0-9]{40})\z");
        }

        static byte[] ListDevices()
        {
            const string request = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict>"
                + "<key>MessageType</key><string>ListDevices</string><key>ProgName</key><string>ihomy</string>"
                + "<key>ClientVersionString</key><string>ihomy</string></dict></plist>";
            using (var socket = new TcpClient(AddressFamily.InterNetwork))
            {
                if (!socket.ConnectAsync(IPAddress.Loopback, 27015).Wait(900)) return null;
                socket.ReceiveTimeout = socket.SendTimeout = 1100;
                using (var stream = socket.GetStream())
                using (var reader = new BinaryReader(stream))
                using (var writer = new BinaryWriter(stream))
                {
                    byte[] data = Utf8.GetBytes(request);
                    writer.Write(data.Length + 16);
                    writer.Write(1); writer.Write(8); writer.Write(1);
                    writer.Write(data);
                    writer.Flush();
                    int size = reader.ReadInt32();
                    if (size <= 16 || size > 1024 * 1024 || reader.ReadInt32() != 1
                        || reader.ReadInt32() != 8 || reader.ReadInt32() != 1) return null;
                    byte[] reply = reader.ReadBytes(size - 16);
                    return reply.Length == size - 16 ? reply : null;
                }
            }
        }

        static XElement Value(XElement dict, string key, string kind)
        {
            if (dict == null) return null;
            var k = dict.Elements("key").SingleOrDefault(e => e.Value == key);
            var v = k == null ? null : k.ElementsAfterSelf().FirstOrDefault();
            return v != null && v.Name == kind ? v : null;
        }

        // DNS-SD 接收未转义的实例名。按 DNS 字节还原 \.、\\、\DDD，禁止额外标签。
        internal static string Instance(string full)
        {
            if (full == null || full.Length > 300 || !full.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)) return null;
            var src = Utf8.GetBytes(full.Substring(0, full.Length - Suffix.Length));
            var bytes = new List<byte>();
            for (int i = 0; i < src.Length; i++)
            {
                int c = src[i];
                if (c == '.') return null;
                if (c == '\\')
                {
                    if (++i >= src.Length) return null;
                    c = src[i];
                    if (c != '.' && c != '\\')
                    {
                        if (i + 2 >= src.Length) return null;
                        c = 0;
                        for (int j = 0; j < 3; j++)
                        {
                            int d = src[i + j] - '0';
                            if (d < 0 || d > 9) return null;
                            c = c * 10 + d;
                        }
                        i += 2;
                    }
                }
                if (c < 32 || c == 127 || c > 255 || bytes.Count >= 63) return null;
                bytes.Add((byte)c);
            }
            try { return bytes.Count == 0 ? null : Utf8.GetString(bytes.ToArray()); }
            catch (DecoderFallbackException) { return null; }
        }

        internal static List<Target> Parse(byte[] xml, HashSet<string> allowed, HashSet<string> present = null)
        {
            var results = new List<Target>();
            if (xml == null || allowed == null || allowed.Count == 0) return results;
            var policy = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 1048576 };
            XElement array;
            using (var r = XmlReader.Create(new MemoryStream(xml), policy))
                array = Value(XElement.Load(r).Element("dict"), "DeviceList", "array");
            if (array == null) return results;
            foreach (var item in array.Elements("dict"))
            {
                if (results.Count >= 32) break;
                try
                {
                    var p = Value(item, "Properties", "dict");
                    string link = (string)Value(p,"ConnectionType","string");
                    if (link != "Network" && link != "USB") continue;
                    string id = (string)Value(p,"SerialNumber","string");
                    if (!ValidId(id) || !allowed.Contains(id)) continue;
                    present?.Add(id);
                    if (link == "USB") continue;
                    uint index;
                    if (!uint.TryParse((string)Value(p,"InterfaceIndex","integer"), out index) || index == 0 || index > int.MaxValue) continue;
                    string service = Instance((string)Value(p,"EscapedFullServiceName","string"));
                    string blob = (string)Value(p,"NetworkAddress","data");
                    if (service == null || blob == null || blob.Length > 512) continue;
                    byte[] addr = Convert.FromBase64String(blob);
                    if (addr.Length != 128 || addr[0] != 23 || addr[1] != 0 || addr[8] != 0xfe || (addr[9] & 0xc0) != 0x80) continue;
                    results.Add(new Target { Id = id, Index = index, Name = service, V6 = addr.Skip(8).Take(16).ToArray() });
                }
                catch (FormatException) { }
                catch (InvalidOperationException) { }
            }
            return results;
        }

        internal sealed class Target
        {
            internal string Id, Name, Host;
            internal uint Index;
            internal byte[] V6;
            internal bool Matched;
            internal HashSet<string> Addresses = new HashSet<string>();
            internal void Record(uint index, string host, ushort type, byte[] raw, bool add)
            {
                if (index != Index || string.IsNullOrEmpty(Host) || !string.Equals(Host,host,StringComparison.OrdinalIgnoreCase)) return;
                if (type == 28 && raw.SequenceEqual(V6)) Matched = add;
                if (type != 1 || raw.Length != 4) return;
                if (!(raw[0] == 10 || raw[0] == 172 && raw[1] >= 16 && raw[1] <= 31 || raw[0] == 192 && raw[1] == 168)) return;
                string address = new IPAddress(raw).ToString();
                if (add) Addresses.Add(address); else Addresses.Remove(address);
            }
            internal string Result()
            {
                if (!Matched || Addresses.Count != 1) return "";
                return Id + " " + BitConverter.ToString(V6).Replace("-", "").ToLowerInvariant() + " " + Addresses.Single();
            }
        }

        static byte[] CString(string s) { return Utf8.GetBytes(s + "\0"); }
        static string Read(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            int n = 0;
            while (n < 1024 && Marshal.ReadByte(p, n) != 0) n++;
            if (n == 1024) return null;
            byte[] data = new byte[n];
            Marshal.Copy(p, data, 0, n);
            return Utf8.GetString(data);
        }

        static string Lookup(Target t, Stopwatch clock)
        {
            IntPtr service = IntPtr.Zero, aaaa = IntPtr.Zero, a = IntPtr.Zero;
            bool more = false, failed = false;
            Resolved resolve = (sd,flags,index,error,full,host,port,len,txt,ctx) =>
            {
                try
                {
                    if (error != 0 || index != t.Index || !string.Equals(t.Name,Instance(Read(full)),StringComparison.OrdinalIgnoreCase)) return;
                    string name = Read(host);
                    if (name != null && name.Length <= 255 && name.EndsWith(".local.",StringComparison.OrdinalIgnoreCase)) t.Host = name;
                }
                catch { } // 非托管回调不向外传播异常。
            };
            Answer answer = (sd,flags,index,error,full,type,cls,len,data,ttl,ctx) =>
            {
                try
                {
                    more = (flags & 1) != 0; // kDNSServiceFlagsMoreComing
                    if (error != 0) { failed = true; return; }
                    if (cls != 1 || data == IntPtr.Zero || (len != 4 && len != 16)) return;
                    byte[] buf = new byte[len];
                    Marshal.Copy(data, buf, 0, len);
                    t.Record(index,Read(full),type,buf,(flags & 2) != 0 && ttl > 0);
                }
                catch { }
            };
            try
            {
                if (clock.ElapsedMilliseconds >= Limit || DNSServiceResolve(out service,0,t.Index,CString(t.Name),CString(Service),
                    CString("local."),resolve,IntPtr.Zero) != 0) return "";
                while (t.Host == null && clock.ElapsedMilliseconds < Limit)
                    if (!Pump(service)) return "";
                if (t.Host == null || DNSServiceQueryRecord(out aaaa,0,t.Index,CString(t.Host),28,1,answer,IntPtr.Zero) != 0) return "";
                while ((!t.Matched || more) && clock.ElapsedMilliseconds < Limit)
                    if (!Pump(aaaa) || failed) return "";
                if (!t.Matched || more || DNSServiceQueryRecord(out a,0,t.Index,CString(t.Host),1,1,answer,IntPtr.Zero) != 0) return "";
                // 同一主机可能返回多条 A。再收 150 毫秒，预算耗尽或还有待收记录时不采用。
                long until = Limit;
                bool first = true;
                while (clock.ElapsedMilliseconds < until)
                {
                    if (!Pump(a,(int)Math.Max(1L,Math.Min(70L,until - clock.ElapsedMilliseconds))) || failed) return "";
                    if (first && t.Addresses.Count != 0)
                    {
                        first = false;
                        until = clock.ElapsedMilliseconds + 150;
                        if (until > Limit) return "";
                    }
                }
                return more ? "" : t.Result();
            }
            catch { return ""; }
            finally
            {
                if (a != IntPtr.Zero) DNSServiceRefDeallocate(a);
                if (aaaa != IntPtr.Zero) DNSServiceRefDeallocate(aaaa);
                if (service != IntPtr.Zero) DNSServiceRefDeallocate(service);
                GC.KeepAlive(resolve); GC.KeepAlive(answer);
            }
        }

        // DNSServiceProcessResult 会阻塞，只在套接字有可读数据时调用。
        static bool Pump(IntPtr service, int wait = 70)
        {
            var sock = new Poll { Socket = DNSServiceRefSockFD(service), Events = 0x0100 };
            int n = WSAPoll(ref sock,1,wait);
            return n == 0 || n > 0 && (sock.Ready & 0x0100) != 0 && DNSServiceProcessResult(service) == 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Poll { public IntPtr Socket; public short Events, Ready; }
        delegate void Resolved(IntPtr sd,uint flags,uint index,int error,IntPtr full,IntPtr host,ushort port,ushort len,IntPtr txt,IntPtr ctx);
        delegate void Answer(IntPtr sd,uint flags,uint index,int error,IntPtr full,ushort type,ushort cls,ushort len,IntPtr data,uint ttl,IntPtr ctx);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("ws2_32.dll")]
        static extern int WSAPoll(ref Poll sock, uint count, int wait);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("dnssd.dll")]
        static extern int DNSServiceResolve(out IntPtr sd,uint flags,uint index,byte[] name,byte[] type,byte[] domain,Resolved cb,IntPtr ctx);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("dnssd.dll")]
        static extern int DNSServiceQueryRecord(out IntPtr sd,uint flags,uint index,byte[] name,ushort type,ushort cls,Answer cb,IntPtr ctx);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("dnssd.dll")]
        static extern IntPtr DNSServiceRefSockFD(IntPtr sd);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("dnssd.dll")]
        static extern int DNSServiceProcessResult(IntPtr sd);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("dnssd.dll")]
        static extern void DNSServiceRefDeallocate(IntPtr sd);
    }
}
