using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace IhomySigner
{
    internal static class WifiResolverTests
    {
        const string First = "00000001-AABBCCDDEE000001";
        const string Second = "1234567890abcdef1234567890abcdef12345678";
        const string Suffix = "._apple-mobdev2._tcp.local.";

        static void Check(bool good, string note)
        {
            if (!good) throw new Exception("WifiResolverTests " + note);
        }

        static XElement Entry(string id, string name, string mode, int index, byte family, byte prefix)
        {
            var a = new byte[128];
            a[0] = family;
            a[8] = prefix;
            a[9] = 128;
            a[23] = 1;
            return new XElement("dict",new XElement("key","Properties"),new XElement("dict",
                new XElement("key","ConnectionType"),new XElement("string",mode),
                new XElement("key","SerialNumber"),new XElement("string",id),
                new XElement("key","InterfaceIndex"),new XElement("integer",index),
                new XElement("key","EscapedFullServiceName"),new XElement("string",name),
                new XElement("key","NetworkAddress"),new XElement("data",Convert.ToBase64String(a))));
        }

        public static void Run()
        {
            Check(WifiResolver.Instance(@"test\.one\032name\\n" + Suffix) == @"test.one name\n","转义字符");
            Check(WifiResolver.Instance(@"\228\184\128" + Suffix) == "一","UTF-8");
            foreach (var bad in new[] {"", "a.b", "a\\", @"\000", @"\300", @"\999", @"\255", new string('a',64)})
                Check(WifiResolver.Instance(bad + Suffix) == null, "无效服务名");
            Check(WifiResolver.Instance("phone._other._tcp.local.") == null, "限定服务");
            var list = new XElement("array",
                Entry(First,"test"+Suffix,"Network",12,23,254),
                Entry(Second,"extra"+Suffix,"Network",12,23,254),
                Entry(First,"x"+Suffix,"USB",12,23,254),
                Entry(First,"x"+Suffix,"Network",0,23,254),
                Entry(First,"x"+Suffix,"Network",12,2,254),
                Entry(First,"x"+Suffix,"Network",12,23,32),
                Entry(First,"x.invalid.","Network",12,23,254));
            byte[] xml = Encoding.UTF8.GetBytes(new XElement("plist",new XElement("dict",new XElement("key","DeviceList"),list)).ToString());
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Check(WifiResolver.Parse(xml,ids).Count == 0,"空名单");
            ids.Add(First.ToLowerInvariant());
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var device = WifiResolver.Parse(xml,ids,present).Single();
            Check(present.SetEquals(ids),"只统计已经绑定且在线的设备");
            foreach (var link in new[] {"USB","Network"})
            {
                var physical = new XElement("plist",new XElement("dict",new XElement("key","DeviceList"),
                    new XElement("array",Entry(First,"test"+Suffix,link,12,2,254))));
                present.Clear();
                Check(WifiResolver.Parse(Encoding.UTF8.GetBytes(physical.ToString()),ids,present).Count == 0 &&
                    present.SetEquals(ids),"已连接设备无需再次唤起 "+link);
            }
            Check(device.Id == First && device.Index == 12 && device.Name == "test","筛选 Windows 记录");
            ids.Add(Second);
            Check(WifiResolver.Parse(xml,ids).Count == 2,"多设备");

            device.Host = "phone.local.";
            byte[] ip = { 192,168,10,23 };
            device.Record(12,"other.local.",1,ip,true);
            device.Record(99,device.Host,1,ip,true);
            foreach (byte f in new byte[] {0, 8, 127, 224, 255}) device.Record(12,device.Host,1,new byte[]{f,0,0,1},true);
            Check(device.Addresses.Count == 0,"拒绝错接口、主机或非局域网地址");
            device.Record(12,device.Host,1,ip,true);
            device.Record(13,device.Host,28,device.V6,true);
            device.Record(12,"other.local.",28,device.V6,true);
            device.Record(12,device.Host,28,new byte[16],true);
            Check(device.Result() == "","仅凭 A 或错误 AAAA 不予使用");
            device.Record(12,"PHONE.local.",28,device.V6,true);
            Check(device.Result() == First+" fe800000000000000000000000000001 192.168.10.23","结果格式");
            string line = device.Result();
            string other = line.Replace(First,Second);
            Check(WifiResolver.Results(new[]{line,line,other,""}) == line+"\n"+other, "重复映射合并");
            Check(WifiResolver.Results(new[]{line,line.Replace(First,First.ToLowerInvariant()).Replace(".23",".24"),other}) == other, "同设备冲突跳过");
            device.Record(12,device.Host,1,new byte[]{10,1,1,1},true);
            Check(device.Result() == "","存在多个候选 IP");
            device.Record(12,device.Host,1,new byte[]{10,1,1,1},false);
            device.Record(12,device.Host,28,device.V6,false);
            Check(device.Result() == "","已撤销的 AAAA");
        }
    }
}
