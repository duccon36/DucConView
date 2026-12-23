using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DucConView
{
    public class UsbDeviceInfo
    {
        public int DeviceId;
        public string Udid;
    }

    public static class Usbmux
    {
        private const string Host = "127.0.0.1";
        private const int Port = 27015;

        private static byte[] PackPlist(string xml, uint tag)
        {
            byte[] payload = Encoding.UTF8.GetBytes(xml);
            byte[] pkt = new byte[16 + payload.Length];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)pkt.Length), 0, pkt, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((uint)1), 0, pkt, 4, 4); // version 1 = plist
            Buffer.BlockCopy(BitConverter.GetBytes((uint)8), 0, pkt, 8, 4); // message 8 = plist
            Buffer.BlockCopy(BitConverter.GetBytes(tag), 0, pkt, 12, 4);
            Buffer.BlockCopy(payload, 0, pkt, 16, payload.Length);
            return pkt;
        }

        private static string PlistDoc(string inner)
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                   "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
                   "<plist version=\"1.0\"><dict>" + inner + "</dict></plist>";
        }

        private static int Htons(int port)
        {
            return ((port & 0xff) << 8) | ((port >> 8) & 0xff);
        }

        private static void ReadExact(NetworkStream ns, byte[] buf, int offset, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = ns.Read(buf, offset + got, count - got);
                if (n <= 0) throw new IOException("usbmuxd closed connection");
                got += n;
            }
        }

        private static string ReadPacket(NetworkStream ns)
        {
            byte[] hdr = new byte[16];
            ReadExact(ns, hdr, 0, 16);
            int total = (int)BitConverter.ToUInt32(hdr, 0);
            if (total < 16 || total > 10 * 1024 * 1024) throw new IOException("Invalid usbmuxd packet");
            byte[] body = new byte[total - 16];
            ReadExact(ns, body, 0, body.Length);
            return Encoding.UTF8.GetString(body);
        }

        public static List<UsbDeviceInfo> ListDevices()
        {
            using (var client = new TcpClient())
            {
                client.NoDelay = true;
                var ar = client.BeginConnect(Host, Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2000, false))
                    throw new IOException("USBMUX_OFFLINE");
                try { client.EndConnect(ar); }
                catch (SocketException) { throw new IOException("USBMUX_OFFLINE"); }

                NetworkStream ns = client.GetStream();
                ns.ReadTimeout = 4000;
                ns.WriteTimeout = 4000;
                string req = PlistDoc(
                    "<key>MessageType</key><string>ListDevices</string>" +
                    "<key>ClientVersionString</key><string>DucConView</string>" +
                    "<key>ProgName</key><string>DucConView</string>");
                byte[] pkt = PackPlist(req, 1);
                ns.Write(pkt, 0, pkt.Length);

                string xml = ReadPacket(ns);
                var result = new List<UsbDeviceInfo>();
                string[] parts = xml.Split(new[] { "<key>DeviceID</key>" }, StringSplitOptions.None);
                for (int i = 1; i < parts.Length; i++)
                {
                    string seg = parts[i];
                    var idM = Regex.Match(seg, @"<integer>(\d+)</integer>");
                    var typeM = Regex.Match(seg, @"<key>ConnectionType</key>\s*<string>([^<]+)</string>");
                    var udidM = Regex.Match(seg, @"<key>SerialNumber</key>\s*<string>([^<]+)</string>");
                    if (idM.Success && udidM.Success && (!typeM.Success || typeM.Groups[1].Value == "USB"))
                    {
                        result.Add(new UsbDeviceInfo
                        {
                            DeviceId = int.Parse(idM.Groups[1].Value),
                            Udid = udidM.Groups[1].Value.Trim()
                        });
                    }
                }
                return result;
            }
        }

        public static TcpClient Connect(string udid, int port)
        {
            var list = ListDevices();
            UsbDeviceInfo found = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Udid == udid) { found = list[i]; break; }
            }
            if (found == null) throw new IOException("USB device not connected");

            var client = new TcpClient();
            client.NoDelay = true;
            try
            {
                var ar = client.BeginConnect(Host, Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2000, false))
                    throw new IOException("USBMUX_OFFLINE");
                client.EndConnect(ar);

                NetworkStream ns = client.GetStream();
                ns.ReadTimeout = 4000;
                ns.WriteTimeout = 4000;
                string req = PlistDoc(
                    "<key>MessageType</key><string>Connect</string>" +
                    "<key>DeviceID</key><integer>" + found.DeviceId + "</integer>" +
                    "<key>PortNumber</key><integer>" + Htons(port) + "</integer>" +
                    "<key>ClientVersionString</key><string>DucConView</string>" +
                    "<key>ProgName</key><string>DucConView</string>");
                byte[] pkt = PackPlist(req, 2);
                ns.Write(pkt, 0, pkt.Length);

                string xml = ReadPacket(ns);
                var numM = Regex.Match(xml, @"<key>Number</key>\s*<integer>(-?\d+)</integer>");
                int code = numM.Success ? int.Parse(numM.Groups[1].Value) : -1;
                if (code != 0) throw new IOException("usbmuxd connect failed (code " + code + ")");

                ns.ReadTimeout = System.Threading.Timeout.Infinite;
                ns.WriteTimeout = 5000;
                return client;
            }
            catch
            {
                try { client.Close(); } catch { }
                throw;
            }
        }
        public static string GetWifiMac(string udid)
        {
            try
            {
                using (var c = Connect(udid, 62078))
                {
                    var ns = c.GetStream();
                    ns.ReadTimeout = 1500;
                    ns.WriteTimeout = 1500;
                    string req = PlistDoc("<key>Request</key><string>GetValue</string><key>Key</key><string>WiFiAddress</string>");
                    byte[] payload = Encoding.UTF8.GetBytes(req);
                    byte[] pkt = new byte[4 + payload.Length];
                    pkt[0] = (byte)(payload.Length >> 24);
                    pkt[1] = (byte)(payload.Length >> 16);
                    pkt[2] = (byte)(payload.Length >> 8);
                    pkt[3] = (byte)(payload.Length & 255);
                    Buffer.BlockCopy(payload, 0, pkt, 4, payload.Length);
                    ns.Write(pkt, 0, pkt.Length);

                    byte[] hdr = new byte[4];
                    ReadExact(ns, hdr, 0, 4);
                    int len = (hdr[0] << 24) | (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
                    if (len <= 0 || len > 65536) return null;
                    byte[] body = new byte[len];
                    ReadExact(ns, body, 0, len);
                    string xml = Encoding.UTF8.GetString(body);
                    var m = Regex.Match(xml, @"<key>Value</key>\s*<string>([^<]+)</string>");
                    return m.Success ? m.Groups[1].Value.Trim().ToLowerInvariant() : null;
                }
            }
            catch { return null; }
        }
    }
}
