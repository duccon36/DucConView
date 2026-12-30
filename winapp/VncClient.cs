using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DucConView
{
    public class DeviceConfig
    {
        public string Id;
        public string Type = "usb"; // "usb" or "wifi"
        public string Udid;
        public string WifiMac;
        public string Name;
        public string Tag = "";
        public string Host;
        public int Port = 5901;
        public string Password = "";
    }

    internal class PersistentZlib
    {
        private readonly ChunkStream _src = new ChunkStream();
        private DeflateStream _deflate;
        private bool _headerRead;

        public void Reset()
        {
            _src.Clear();
            _deflate = null;
            _headerRead = false;
        }

        public byte[] Decompress(byte[] compressed, int expectedLen)
        {
            int offset = 0;
            if (!_headerRead)
            {
                if (compressed.Length < 2) throw new IOException("Short zlib header");
                offset = 2;
                _headerRead = true;
                _deflate = new DeflateStream(_src, CompressionMode.Decompress, true);
            }
            _src.Push(compressed, offset, compressed.Length - offset);
            byte[] outBuf = new byte[expectedLen];
            int got = 0;
            while (got < expectedLen)
            {
                int n = _deflate.Read(outBuf, got, expectedLen - got);
                if (n <= 0) break;
                got += n;
            }
            return outBuf;
        }

        private class ChunkStream : Stream
        {
            private byte[] _buf = new byte[0];
            private int _pos;
            public void Clear() { _buf = new byte[0]; _pos = 0; }
            public void Push(byte[] data, int off, int len)
            {
                int rem = _buf.Length - _pos;
                byte[] next = new byte[rem + len];
                if (rem > 0) Buffer.BlockCopy(_buf, _pos, next, 0, rem);
                Buffer.BlockCopy(data, off, next, rem, len);
                _buf = next;
                _pos = 0;
            }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int avail = _buf.Length - _pos;
                if (avail <= 0) return 0;
                int n = Math.Min(avail, count);
                Buffer.BlockCopy(_buf, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return _buf.Length - _pos; } }
            public override long Position { get { return _pos; } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }
    }

    public class VncClient : IDisposable
    {
        public DeviceConfig Config { get; private set; }
        public int FbWidth { get; private set; }
        public int FbHeight { get; private set; }
        public bool IsConnected { get { return _connected; } }
        public string ActiveTransport { get; private set; }
        public volatile int ConnectedTick;

        public event Action<string, bool> StatusChanged;
        public event Action<string> ClipboardReceived;

        // Raw top-down BGRA32 framebuffer (drawn via Win32 StretchDIBits, zero GDI+ lock)
        private readonly object _frameLock = new object();
        private byte[] _pixels;
        private byte[] _decodeBuf;
        private int _dirty;

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("gdi32.dll")]
        private static extern int SetStretchBltMode(IntPtr hdc, int iStretchMode);

        [DllImport("gdi32.dll")]
        private static extern int StretchDIBits(
            IntPtr hdc, int xDest, int yDest, int destWidth, int destHeight,
            int xSrc, int ySrc, int srcWidth, int srcHeight,
            byte[] lpBits, ref BITMAPINFOHEADER lpbmi, uint iUsage, uint rop);

        private readonly object _sendLock = new object();
        private readonly ConcurrentQueue<byte[]> _outQueue = new ConcurrentQueue<byte[]>();
        private readonly AutoResetEvent _outSignal = new AutoResetEvent(false);
        private byte[] _latestMove;

        private Thread _readThread;
        private Thread _writeThread;
        private volatile bool _running;
        private volatile bool _connected;
        private volatile int _quality = 5;
        private volatile bool _needSendEncodings;

        private TcpClient _tcp;
        private NetworkStream _ns;
        private BufferedStream _reader;

        private long _lastRxTick;
        private System.Threading.Timer _keepAliveTimer;

        private int _lastMask;

        public int FrameCount;
        public long ByteCount;

        private readonly PersistentZlib[] _zstreams = new[]
        {
            new PersistentZlib(), new PersistentZlib(), new PersistentZlib(), new PersistentZlib()
        };

        public VncClient(DeviceConfig cfg)
        {
            Config = cfg;
        }

        public bool ConsumeDirty()
        {
            return Interlocked.Exchange(ref _dirty, 0) != 0;
        }

        public void MarkDirty()
        {
            Interlocked.Exchange(ref _dirty, 1);
        }

        public bool DrawToHdc(IntPtr hdc, int destW, int destH, bool highQuality)
        {
            lock (_frameLock)
            {
                if (_pixels == null || FbWidth <= 0 || FbHeight <= 0) return false;
                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                    biWidth = FbWidth,
                    biHeight = -FbHeight, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                };
                // COLORONCOLOR (3) is ~10x faster than HALFTONE (4) for multi-tile grids; use HALFTONE only for ZoomForm
                SetStretchBltMode(hdc, highQuality ? 4 : 3);
                StretchDIBits(hdc, 0, 0, destW, destH, 0, 0, FbWidth, FbHeight, _pixels, ref bmi, 0, 0x00CC0020);
                return true;
            }
        }

        public void SetQuality(int q)
        {
            if (q < 0) q = 0;
            if (q > 9) q = 9;
            if (_quality == q) return;
            _quality = q;
            _needSendEncodings = true;
            if (_connected) EnqueuePacket(BuildEncodingsPacket());
        }

        public void Start()
        {
            Stop();
            _running = true;
            _lastRxTick = Environment.TickCount;
            _readThread = new Thread(RunLoop) { IsBackground = true, Name = "VNC-R-" + Config.Name };
            _writeThread = new Thread(WriteLoop) { IsBackground = true, Name = "VNC-W-" + Config.Name };
            _readThread.Start();
            _writeThread.Start();
            // Every 5s of silence, send an incremental FUR to keep Wi-Fi radio & NAT alive (zero pixels if static)
            _keepAliveTimer = new System.Threading.Timer(_ =>
            {
                if (!_running || !_connected) return;
                if ((uint)(Environment.TickCount - _lastRxTick) >= 5000)
                    EnqueuePacket(BuildUpdateRequest(true));
            }, null, 5000, 5000);
        }

        public void ReconnectNow()
        {
            CloseSocket();
        }

        public void Stop()
        {
            _running = false;
            var kt = _keepAliveTimer; _keepAliveTimer = null;
            if (kt != null) try { kt.Dispose(); } catch { }
            CloseSocket();
            try { _outSignal.Set(); } catch { }
        }

        public void Dispose()
        {
            Stop();
            try { _outSignal.Dispose(); } catch { }
        }

        private void CloseSocket()
        {
            _connected = false;
            var tcp = _tcp;
            _tcp = null;
            _ns = null;
            _reader = null;
            if (tcp != null) try { tcp.Close(); } catch { }
            byte[] dummy;
            while (_outQueue.TryDequeue(out dummy)) { }
            Interlocked.Exchange(ref _latestMove, null);
        }

        private void FireStatus(string text, bool ok)
        {
            var ev = StatusChanged;
            if (ev != null) ev(text, ok);
        }

        // Dedicated non-blocking writer thread: UI thread NEVER waits on TCP
        private void WriteLoop()
        {
            int lastMoveSent = 0;
            while (_running)
            {
                int waitMs = 50;
                if (_latestMove != null && _connected)
                {
                    int elapsed = (int)(uint)(Environment.TickCount - lastMoveSent);
                    waitMs = elapsed >= 12 ? 0 : (12 - elapsed);
                }
                if (waitMs > 0) _outSignal.WaitOne(waitMs);
                if (!_running || !_connected) continue;
                try
                {
                    byte[] pkt;
                    while (_outQueue.TryDequeue(out pkt))
                    {
                        if (!_connected) break;
                        WriteRaw(pkt);
                    }
                    // Smooth ~80 Hz move pacing with exact remaining wait (zero 20ms jitter!)
                    if (_latestMove != null && (uint)(Environment.TickCount - lastMoveSent) >= 12)
                    {
                        byte[] mv = Interlocked.Exchange(ref _latestMove, null);
                        if (mv != null && _connected)
                        {
                            WriteRaw(mv);
                            lastMoveSent = Environment.TickCount;
                        }
                    }
                }
                catch
                {
                    CloseSocket();
                }
            }
        }

        private void EnqueuePacket(byte[] pkt)
        {
            if (!_connected) return;
            _outQueue.Enqueue(pkt);
            _outSignal.Set();
        }

        private void RunLoop()
        {
            int tries = 0;
            while (_running)
            {
                try
                {
                    FireStatus(FbWidth > 0 ? "nối lại..." : "kết nối...", false);
                    ConnectOnce();
                    tries = 0;
                    _connected = true;
                    FireStatus("online", true);
                    ReadMessagesLoop();
                }
                catch
                {
                }
                finally
                {
                    CloseSocket();
                }

                if (!_running) break;
                FireStatus("mất kết nối", false);
                int delay = tries == 0 ? 150 : Math.Min(4000, 500 * (1 << Math.Min(tries - 1, 3)));
                tries++;
                int waited = 0;
                while (_running && waited < delay)
                {
                    Thread.Sleep(50);
                    waited += 50;
                }
            }
        }

        public double CompareTopStrip(byte[] otherBgra, int ow, int stripH)
        {
            lock (_frameLock)
            {
                if (_pixels == null || FbWidth != ow || FbHeight < stripH) return 999.0;
                int total = ow * stripH;
                if (otherBgra == null || otherBgra.Length < total * 4) return 999.0;
                long diff = 0, sum = 0, sumSq = 0;
                int samples = 0;
                for (int i = 0; i < total; i += 2)
                {
                    int o = i * 4;
                    int b0 = _pixels[o], g0 = _pixels[o + 1], r0 = _pixels[o + 2];
                    int b1 = otherBgra[o], g1 = otherBgra[o + 1], r1 = otherBgra[o + 2];
                    diff += Math.Abs(b0 - b1) + Math.Abs(g0 - g1) + Math.Abs(r0 - r1);
                    int lum = (r1 + g1 + b1) / 3;
                    sum += lum;
                    sumSq += (long)lum * lum;
                    samples += 3;
                }
                if (samples == 0) return 999.0;
                // Reject blank / uniform black screens so two sleeping phones never falsely match
                int px = samples / 3;
                double mean = (double)sum / px;
                double variance = (double)sumSq / px - mean * mean;
                if (variance < 64.0) return 999.0;
                return (double)diff / samples;
            }
        }

        // Grab a tiny top strip (Raw BGRA32) from a Wi-Fi VNC host to match against live USB tiles
        public static byte[] GrabTopStrip(string host, int port, int stripH, out int fbW)
        {
            fbW = 0;
            try
            {
                using (var c = new TcpClient())
                {
                    c.NoDelay = true;
                    var ar = c.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(1200, false)) return null;
                    c.EndConnect(ar);
                    var ns = c.GetStream();
                    ns.ReadTimeout = 1500;
                    ns.WriteTimeout = 1500;
                    Action<byte[], int> rx = (buf, cnt) =>
                    {
                        int g = 0;
                        while (g < cnt) { int n = ns.Read(buf, g, cnt - g); if (n <= 0) throw new IOException(); g += n; }
                    };
                    byte[] b = new byte[24];
                    rx(b, 12);
                    if (!Encoding.ASCII.GetString(b, 0, 4).Equals("RFB ")) return null;
                    byte[] ver = Encoding.ASCII.GetBytes("RFB 003.008\n");
                    ns.Write(ver, 0, ver.Length);
                    rx(b, 1); int nsCount = b[0];
                    if (nsCount == 0) return null;
                    byte[] secs = new byte[nsCount]; rx(secs, nsCount);
                    if (Array.IndexOf(secs, (byte)1) < 0) return null;
                    ns.Write(new byte[] { 1 }, 0, 1);
                    rx(b, 4); // SecurityResult
                    if (b[0] != 0 || b[1] != 0 || b[2] != 0 || b[3] != 0) return null;
                    ns.Write(new byte[] { 1 }, 0, 1); // ClientInit shared
                    rx(b, 24);
                    int w = (b[0] << 8) | b[1];
                    int h = (b[2] << 8) | b[3];
                    int nl = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
                    if (nl > 0 && nl < 4096) rx(new byte[nl], nl);
                    if (w <= 0 || h < stripH) return null;
                    fbW = w;
                    // SetPixelFormat 32bpp BGRA + SetEncodings Raw(0) + FUR for top strip only
                    byte[] spf = new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 };
                    byte[] se = new byte[] { 2, 0, 0, 1, 0, 0, 0, 0 };
                    byte[] fur = new byte[] { 3, 0, 0, 0, 0, 0, (byte)(w >> 8), (byte)(w & 255), (byte)(stripH >> 8), (byte)(stripH & 255) };
                    ns.Write(spf, 0, spf.Length);
                    ns.Write(se, 0, se.Length);
                    ns.Write(fur, 0, fur.Length);
                    rx(b, 4);
                    if (b[0] != 0) return null;
                    int rects = (b[2] << 8) | b[3];
                    byte[] outStrip = new byte[w * stripH * 4];
                    for (int r = 0; r < rects; r++)
                    {
                        rx(b, 12);
                        int rx0 = (b[0] << 8) | b[1], ry0 = (b[2] << 8) | b[3];
                        int rw = (b[4] << 8) | b[5], rh = (b[6] << 8) | b[7];
                        int enc = (b[8] << 24) | (b[9] << 16) | (b[10] << 8) | b[11];
                        if (enc != 0) return null;
                        byte[] raw = new byte[rw * rh * 4];
                        rx(raw, raw.Length);
                        for (int row = 0; row < rh && ry0 + row < stripH; row++)
                        {
                            int copyW = Math.Min(rw, w - rx0);
                            if (copyW > 0) Buffer.BlockCopy(raw, row * rw * 4, outStrip, ((ry0 + row) * w + rx0) * 4, copyW * 4);
                        }
                    }
                    return outStrip;
                }
            }
            catch { return null; }
        }

        private void ConnectOnce()
        {
            for (int i = 0; i < 4; i++) _zstreams[i].Reset();

            bool connectedUsb = false;
            if (!string.IsNullOrEmpty(Config.Udid))
            {
                try
                {
                    _tcp = Usbmux.Connect(Config.Udid, Config.Port);
                    ActiveTransport = "usb";
                    connectedUsb = true;
                }
                catch
                {
                    if (string.IsNullOrEmpty(Config.Host) || Config.Host.StartsWith("USB:")) throw;
                }
            }

            if (!connectedUsb)
            {
                var c = new TcpClient();
                c.NoDelay = true;
                var ar = c.BeginConnect(Config.Host, Config.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(5000, false))
                {
                    try { c.Close(); } catch { }
                    throw new IOException("Connect timeout");
                }
                c.EndConnect(ar);
                _tcp = c;
                ActiveTransport = "wifi";
            }

            _tcp.NoDelay = true;
            _tcp.ReceiveBufferSize = 256 * 1024;
            _tcp.SendBufferSize = 64 * 1024;
            EnableTcpKeepAlive(_tcp.Client, 5000, 1000);
            _lastRxTick = Environment.TickCount;
            _ns = _tcp.GetStream();
            _ns.WriteTimeout = 5000;
            _reader = new BufferedStream(_ns, 65536);

            // 1. ProtocolVersion
            byte[] ver = ReadExact(12);
            if (!Encoding.ASCII.GetString(ver).StartsWith("RFB ")) throw new IOException("Bad RFB banner");
            WriteRaw(Encoding.ASCII.GetBytes("RFB 003.008\n"));

            // 2. Security
            int numSec = ReadByte();
            if (numSec == 0) throw new IOException("Server refused");
            byte[] types = ReadExact(numSec);
            bool hasNone = false, hasVncAuth = false;
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i] == 1) hasNone = true;
                if (types[i] == 2) hasVncAuth = true;
            }
            if (hasNone) WriteRaw(new byte[] { 1 });
            else if (hasVncAuth)
            {
                WriteRaw(new byte[] { 2 });
                WriteRaw(EncryptVncChallenge(ReadExact(16), Config.Password ?? ""));
            }
            else throw new IOException("Unsupported VNC security");

            if (ReadUInt32BE() != 0) throw new IOException("VNC auth failed");

            // 3. ClientInit & ServerInit
            WriteRaw(new byte[] { 1 });
            int w = ReadUInt16BE();
            int h = ReadUInt16BE();
            ReadExact(16);
            int nameLen = (int)ReadUInt32BE();
            if (nameLen > 0 && nameLen < 4096) ReadExact(nameLen);

            ResizeBackBuffer(w, h);

            // 4. SetPixelFormat: 32bpp BGRA
            WriteRaw(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });

            // 5. SetEncodings
            WriteRaw(BuildEncodingsPacket());

            // 6. Full FramebufferUpdateRequest + 1 pipelined incremental request
            ConnectedTick = Environment.TickCount;
            WriteRaw(BuildUpdateRequest(false));
            WriteRaw(BuildUpdateRequest(true));
        }

        private void ResizeBackBuffer(int w, int h)
        {
            if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return;
            lock (_frameLock)
            {
                if (_pixels != null && FbWidth == w && FbHeight == h) return;
                _pixels = new byte[w * h * 4];
                FbWidth = w;
                FbHeight = h;
            }
        }

        private byte[] BuildEncodingsPacket()
        {
            _needSendEncodings = false;
            int q = _quality;
            int[] encs = new[] { 1, 7, 0, -32 + q, -256 + 1, -223 };
            byte[] pkt = new byte[4 + encs.Length * 4];
            pkt[0] = 2;
            pkt[2] = (byte)(encs.Length >> 8);
            pkt[3] = (byte)(encs.Length & 255);
            for (int i = 0; i < encs.Length; i++)
            {
                int v = encs[i], o = 4 + i * 4;
                pkt[o] = (byte)(v >> 24);
                pkt[o + 1] = (byte)(v >> 16);
                pkt[o + 2] = (byte)(v >> 8);
                pkt[o + 3] = (byte)(v & 255);
            }
            return pkt;
        }

        private byte[] BuildUpdateRequest(bool incremental)
        {
            int w = FbWidth, h = FbHeight;
            return new byte[]
            {
                3, (byte)(incremental ? 1 : 0),
                0, 0, 0, 0,
                (byte)(w >> 8), (byte)(w & 255),
                (byte)(h >> 8), (byte)(h & 255)
            };
        }

        private void ReadMessagesLoop()
        {
            while (_running && _connected)
            {
                int msgType = ReadByte();
                if (msgType == 0)
                {
                    ReadByte();
                    int numRects = ReadUInt16BE();
                    // Pipeline: request next frame BEFORE decoding current rects so iPhone encodes N+1 while PC decodes N
                    if (_needSendEncodings) WriteRaw(BuildEncodingsPacket());
                    WriteRaw(BuildUpdateRequest(true));

                    for (int r = 0; r < numRects; r++)
                    {
                        int x = ReadUInt16BE();
                        int y = ReadUInt16BE();
                        int w = ReadUInt16BE();
                        int h = ReadUInt16BE();
                        int enc = (int)ReadUInt32BE();

                        if (enc == -223) ResizeBackBuffer(w, h);
                        else if (enc == 0) DecodeRaw(x, y, w, h);
                        else if (enc == 1) DecodeCopyRect(ReadUInt16BE(), ReadUInt16BE(), x, y, w, h);
                        else if (enc == 7) DecodeTight(x, y, w, h);
                        else throw new IOException("Unsupported encoding " + enc);
                    }

                    Interlocked.Increment(ref FrameCount);
                    _lastRxTick = Environment.TickCount;
                    MarkDirty();
                }
                else if (msgType == 1)
                {
                    ReadExact(3);
                    int n = ReadUInt16BE();
                    ReadExact(n * 6);
                }
                else if (msgType == 2) { }
                else if (msgType == 3) // ServerCutText (iPhone clipboard -> PC clipboard)
                {
                    ReadExact(3);
                    int len = (int)ReadUInt32BE();
                    if (len > 0 && len < 10 * 1024 * 1024)
                    {
                        byte[] raw = ReadExact(len);
                        string txt = Encoding.UTF8.GetString(raw);
                        var ev = ClipboardReceived;
                        if (ev != null && !string.IsNullOrEmpty(txt)) ev(txt);
                    }
                }
                else throw new IOException("Unknown RFB message " + msgType);
            }
        }

        private void BlitBgra(int x, int y, int w, int h, byte[] bgra, int srcStride)
        {
            lock (_frameLock)
            {
                if (_pixels == null || w <= 0 || h <= 0) return;
                int fw = FbWidth, fh = FbHeight;
                if (x < 0 || y < 0 || x + w > fw || y + h > fh) return;
                int dstStride = fw * 4;
                int copyBytes = w * 4;
                for (int row = 0; row < h; row++)
                {
                    Buffer.BlockCopy(bgra, row * srcStride, _pixels, (y + row) * dstStride + x * 4, copyBytes);
                }
            }
        }

        private void DecodeRaw(int x, int y, int w, int h)
        {
            byte[] raw = ReadExact(w * h * 4);
            BlitBgra(x, y, w, h, raw, w * 4);
        }

        private void DecodeCopyRect(int sx, int sy, int dx, int dy, int w, int h)
        {
            lock (_frameLock)
            {
                if (_pixels == null || w <= 0 || h <= 0) return;
                int fw = FbWidth, fh = FbHeight;
                if (sx < 0 || sy < 0 || dx < 0 || dy < 0 || sx + w > fw || sy + h > fh || dx + w > fw || dy + h > fh) return;
                int stride = fw * 4, copyBytes = w * 4;
                byte[] tmp = new byte[h * copyBytes];
                for (int row = 0; row < h; row++)
                    Buffer.BlockCopy(_pixels, (sy + row) * stride + sx * 4, tmp, row * copyBytes, copyBytes);
                for (int row = 0; row < h; row++)
                    Buffer.BlockCopy(tmp, row * copyBytes, _pixels, (dy + row) * stride + dx * 4, copyBytes);
            }
        }

        private int ReadCompactLen()
        {
            int b = ReadByte();
            int len = b & 0x7f;
            if ((b & 0x80) != 0)
            {
                b = ReadByte();
                len |= (b & 0x7f) << 7;
                if ((b & 0x80) != 0)
                {
                    b = ReadByte();
                    len |= (b & 0xff) << 14;
                }
            }
            return len;
        }

        private void DecodeTight(int x, int y, int w, int h)
        {
            int ctl = ReadByte();
            for (int i = 0; i < 4; i++)
                if ((ctl & (1 << i)) != 0) _zstreams[i].Reset();

            int mode = ctl >> 4;
            if (mode == 8) // Fill
            {
                byte[] rgb = ReadExact(3);
                byte b = rgb[2], g = rgb[1], r = rgb[0];
                lock (_frameLock)
                {
                    if (_pixels == null) return;
                    int fw = FbWidth, fh = FbHeight;
                    if (x < 0 || y < 0 || x + w > fw || y + h > fh) return;
                    int stride = fw * 4;
                    for (int row = 0; row < h; row++)
                    {
                        int o = (y + row) * stride + x * 4;
                        for (int col = 0; col < w; col++)
                        {
                            _pixels[o++] = b;
                            _pixels[o++] = g;
                            _pixels[o++] = r;
                            _pixels[o++] = 255;
                        }
                    }
                }
                return;
            }
            if (mode == 9) // JPEG via native multi-threaded WIC (NO GDI+ global lock!)
            {
                int len = ReadCompactLen();
                byte[] jpg = ReadExact(len);
                using (var ms = new MemoryStream(jpg, false))
                {
                    var dec = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapSource src = dec.Frames[0];
                    if (src.Format != PixelFormats.Bgr32 && src.Format != PixelFormats.Bgra32)
                        src = new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
                    int pw = src.PixelWidth, ph = src.PixelHeight;
                    int stride = pw * 4;
                    int needed = stride * ph;
                    if (_decodeBuf == null || _decodeBuf.Length < needed) _decodeBuf = new byte[needed];
                    src.CopyPixels(_decodeBuf, stride, 0);
                    BlitBgra(x, y, Math.Min(w, pw), Math.Min(h, ph), _decodeBuf, stride);
                }
                return;
            }

            int streamId = mode & 3;
            int filterId = (mode & 4) != 0 ? ReadByte() : 0;

            if (filterId == 1) // Palette
            {
                int numColors = ReadByte() + 1;
                byte[] pal = ReadExact(numColors * 3);
                int rowSize = numColors <= 2 ? (w + 7) / 8 : w;
                byte[] idx = ReadTightData(streamId, rowSize * h);
                byte[] bgra = new byte[w * h * 4];
                if (numColors <= 2)
                {
                    for (int row = 0; row < h; row++)
                    {
                        int rOff = row * rowSize;
                        for (int col = 0; col < w; col++)
                        {
                            int ci = (idx[rOff + (col >> 3)] >> (7 - (col & 7))) & 1;
                            int po = ci * 3, o = (row * w + col) * 4;
                            bgra[o] = pal[po + 2]; bgra[o + 1] = pal[po + 1]; bgra[o + 2] = pal[po]; bgra[o + 3] = 255;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < w * h; i++)
                    {
                        int po = idx[i] * 3, o = i * 4;
                        bgra[o] = pal[po + 2]; bgra[o + 1] = pal[po + 1]; bgra[o + 2] = pal[po]; bgra[o + 3] = 255;
                    }
                }
                BlitBgra(x, y, w, h, bgra, w * 4);
            }
            else if (filterId == 2) // Gradient
            {
                byte[] diff = ReadTightData(streamId, w * h * 3);
                byte[] bgra = new byte[w * h * 4];
                byte[] prevRow = new byte[w * 3], curRow = new byte[w * 3];
                for (int row = 0; row < h; row++)
                {
                    for (int col = 0; col < w; col++)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            int left = col > 0 ? curRow[(col - 1) * 3 + c] : 0;
                            int top = row > 0 ? prevRow[col * 3 + c] : 0;
                            int tl = (row > 0 && col > 0) ? prevRow[(col - 1) * 3 + c] : 0;
                            int est = left + top - tl;
                            if (est < 0) est = 0; else if (est > 255) est = 255;
                            curRow[col * 3 + c] = (byte)((est + diff[(row * w + col) * 3 + c]) & 0xff);
                        }
                        int o = (row * w + col) * 4;
                        bgra[o] = curRow[col * 3 + 2]; bgra[o + 1] = curRow[col * 3 + 1]; bgra[o + 2] = curRow[col * 3]; bgra[o + 3] = 255;
                    }
                    Buffer.BlockCopy(curRow, 0, prevRow, 0, w * 3);
                }
                BlitBgra(x, y, w, h, bgra, w * 4);
            }
            else // CopyFilter
            {
                byte[] rgb = ReadTightData(streamId, w * h * 3);
                byte[] bgra = new byte[w * h * 4];
                for (int i = 0; i < w * h; i++)
                {
                    int o = i * 4, r = i * 3;
                    bgra[o] = rgb[r + 2]; bgra[o + 1] = rgb[r + 1]; bgra[o + 2] = rgb[r]; bgra[o + 3] = 255;
                }
                BlitBgra(x, y, w, h, bgra, w * 4);
            }
        }

        private byte[] ReadTightData(int streamId, int uncompressedLen)
        {
            if (uncompressedLen < 12) return ReadExact(uncompressedLen);
            int clen = ReadCompactLen();
            return _zstreams[streamId].Decompress(ReadExact(clen), uncompressedLen);
        }

        // ---- Non-blocking input (instant on UI thread!)
        public void SendPointer(int mask, int x, int y, bool coalesceMove)
        {
            if (!_connected || FbWidth <= 0 || FbHeight <= 0) return;
            if (x < 0) x = 0; else if (x >= FbWidth) x = FbWidth - 1;
            if (y < 0) y = 0; else if (y >= FbHeight) y = FbHeight - 1;
            byte[] pkt = new byte[] { 5, (byte)mask, (byte)(x >> 8), (byte)(x & 255), (byte)(y >> 8), (byte)(y & 255) };

            if (!coalesceMove || mask != _lastMask)
            {
                // Preserve the last dragged point BEFORE releasing the button so fast swipes never get dropped!
                byte[] pending = Interlocked.Exchange(ref _latestMove, null);
                if (pending != null && _lastMask != 0 && mask == 0) _outQueue.Enqueue(pending);
                _lastMask = mask;
                EnqueuePacket(pkt);
            }
            else
            {
                Interlocked.Exchange(ref _latestMove, pkt);
                _outSignal.Set();
            }
        }

        private readonly object _keyLock = new object();

        public void SendKeyTap(uint keysym)
        {
            if (!_connected) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_keyLock)
                {
                    if (!_connected) return;
                    SendKey(keysym, true);
                    Thread.Sleep(18);
                    SendKey(keysym, false);
                    Thread.Sleep(12);
                }
            });
        }

        private const uint KeySuperL = 0xFFEBu; // Standard X11 Super_L -> iOS Command in TrollVNC

        public void SendShortcut(char key)
        {
            if (!_connected) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_keyLock)
                {
                    if (!_connected) return;
                    SendKey(KeySuperL, true);
                    Thread.Sleep(35);
                    SendKey((uint)char.ToLowerInvariant(key), true);
                    Thread.Sleep(45);
                    SendKey((uint)char.ToLowerInvariant(key), false);
                    Thread.Sleep(30);
                    SendKey(KeySuperL, false);
                    Thread.Sleep(20);
                }
            });
        }

        // Standard RFB ClientCutText (msg type 6): puts exact text into iPhone UIPasteboard
        public void SendClientCutText(string text)
        {
            if (!_connected || text == null) return;
            string norm = text.Replace("\r\n", "\n").Replace("\r", "\n");
            byte[] utf8 = Encoding.UTF8.GetBytes(norm);
            byte[] pkt = new byte[8 + utf8.Length];
            pkt[0] = 6;
            pkt[4] = (byte)(utf8.Length >> 24);
            pkt[5] = (byte)(utf8.Length >> 16);
            pkt[6] = (byte)(utf8.Length >> 8);
            pkt[7] = (byte)(utf8.Length & 255);
            Buffer.BlockCopy(utf8, 0, pkt, 8, utf8.Length);
            EnqueuePacket(pkt);
        }

        public void SendKey(uint keysym, bool down)
        {
            if (!_connected) return;
            EnqueuePacket(new byte[]
            {
                4, (byte)(down ? 1 : 0), 0, 0,
                (byte)(keysym >> 24), (byte)(keysym >> 16), (byte)(keysym >> 8), (byte)(keysym & 255)
            });
        }

        public bool SaveScreenshot(string filePath)
        {
            lock (_frameLock)
            {
                if (_pixels == null || FbWidth <= 0 || FbHeight <= 0) return false;
                using (var bmp = new Bitmap(FbWidth, FbHeight, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
                {
                    var data = bmp.LockBits(new Rectangle(0, 0, FbWidth, FbHeight), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    try
                    {
                        int rowBytes = FbWidth * 4;
                        for (int row = 0; row < FbHeight; row++)
                            Marshal.Copy(_pixels, row * rowBytes, IntPtr.Add(data.Scan0, row * data.Stride), rowBytes);
                    }
                    finally { bmp.UnlockBits(data); }
                    bmp.Save(filePath, ImageFormat.Png);
                    return true;
                }
            }
        }

        // Instant, 100% accurate paste via RFB ClientCutText -> iPhone UIPasteboard -> Cmd+V
        // 120ms wait guarantees iOS UIPasteboard XPC commit finishes before Cmd+V fires (no stale paste!)
        public void SendText(string text, bool pressEnter)
        {
            if (!_connected || string.IsNullOrEmpty(text)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_keyLock)
                {
                    if (!_connected) return;
                    SendClientCutText(text);
                    Thread.Sleep(120);
                    SendKey(KeySuperL, true);
                    Thread.Sleep(20);
                    SendKey((uint)'v', true);
                    Thread.Sleep(30);
                    SendKey((uint)'v', false);
                    Thread.Sleep(20);
                    SendKey(KeySuperL, false);
                    if (pressEnter)
                    {
                        Thread.Sleep(60);
                        SendKey(0xff0du, true);
                        Thread.Sleep(20);
                        SendKey(0xff0du, false);
                    }
                }
            });
        }

        public void SendText(string text)
        {
            SendText(text, true);
        }

        public void SendHardwareAction(string action)
        {
            if (!_connected) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int w = FbWidth > 0 ? FbWidth : 376;
                int h = FbHeight > 0 ? FbHeight : 669;
                int cx = w / 2, cy = h / 2;
                if (action == "lock")
                {
                    // TrollVNC: middle mouse button (mask 2) = Power/Lock button
                    SendPointer(2, cx, cy, false);
                    Thread.Sleep(60);
                    SendPointer(0, cx, cy, false);
                }
                else if (action == "volup")
                {
                    SendKey(0x1008FF13u, true); Thread.Sleep(40); SendKey(0x1008FF13u, false);
                }
                else if (action == "voldown")
                {
                    SendKey(0x1008FF11u, true); Thread.Sleep(40); SendKey(0x1008FF11u, false);
                }
                else if (action == "clear")
                {
                    // Cmd+A then Backspace (works in iOS text fields)
                    lock (_keyLock)
                    {
                        if (!_connected) return;
                        SendKey(KeySuperL, true);
                        Thread.Sleep(20);
                        SendKey((uint)'a', true); Thread.Sleep(25); SendKey((uint)'a', false);
                        Thread.Sleep(20);
                        SendKey(KeySuperL, false);
                        Thread.Sleep(35);
                        SendKey(0xFF08u, true); Thread.Sleep(25); SendKey(0xFF08u, false);
                    }
                }
            });
        }

        public void SendNavCommand(string cmd)
        {
            if (!_connected) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int w = FbWidth > 0 ? FbWidth : 376;
                int h = FbHeight > 0 ? FbHeight : 669;
                int cx = w / 2, cy = h / 2;
                if (cmd == "home" || cmd == "switcher")
                {
                    int presses = cmd == "home" ? 1 : 2;
                    for (int i = 0; i < presses; i++)
                    {
                        SendPointer(4, cx, cy, false);
                        Thread.Sleep(60);
                        SendPointer(0, cx, cy, false);
                        if (i < presses - 1) Thread.Sleep(90);
                    }
                }
                else if (cmd == "back")
                {
                    int steps = 12;
                    SendPointer(0, 1, cy, false);
                    SendPointer(1, 1, cy, false);
                    for (int i = 1; i <= steps; i++)
                    {
                        Thread.Sleep(15);
                        SendPointer(1, 1 + (int)(w * 0.75 * i / steps), cy, false);
                    }
                    Thread.Sleep(15);
                    SendPointer(0, 1 + (int)(w * 0.75), cy, false);
                }
            });
        }

        private void WriteRaw(byte[] data)
        {
            lock (_sendLock)
            {
                var ns = _ns;
                if (ns == null) return;
                ns.Write(data, 0, data.Length);
            }
        }

        private int ReadByte()
        {
            int b = _reader.ReadByte();
            if (b < 0) throw new IOException("EOF");
            Interlocked.Increment(ref ByteCount);
            return b;
        }

        private byte[] ReadExact(int n)
        {
            byte[] buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = _reader.Read(buf, got, n - got);
                if (r <= 0) throw new IOException("EOF");
                got += r;
            }
            Interlocked.Add(ref ByteCount, n);
            return buf;
        }

        private int ReadUInt16BE() { byte[] b = ReadExact(2); return (b[0] << 8) | b[1]; }
        private uint ReadUInt32BE() { byte[] b = ReadExact(4); return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3]; }

        private static void EnableTcpKeepAlive(Socket s, uint idleMs, uint intervalMs)
        {
            try
            {
                byte[] ka = new byte[12];
                Buffer.BlockCopy(BitConverter.GetBytes((uint)1), 0, ka, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(idleMs), 0, ka, 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(intervalMs), 0, ka, 8, 4);
                s.IOControl(IOControlCode.KeepAliveValues, ka, null);
            }
            catch { }
        }

        private static byte[] EncryptVncChallenge(byte[] challenge, string password)
        {
            byte[] key = new byte[8];
            byte[] pw = Encoding.ASCII.GetBytes(password);
            for (int i = 0; i < Math.Min(8, pw.Length); i++)
            {
                byte b = pw[i], rev = 0;
                for (int j = 0; j < 8; j++) rev = (byte)((rev << 1) | ((b >> j) & 1));
                key[i] = rev;
            }
            using (var des = new DESCryptoServiceProvider { Key = key, Mode = CipherMode.ECB, Padding = PaddingMode.None })
            using (var enc = des.CreateEncryptor())
            {
                byte[] outBuf = new byte[16];
                enc.TransformBlock(challenge, 0, 8, outBuf, 0);
                enc.TransformBlock(challenge, 8, 8, outBuf, 8);
                return outBuf;
            }
        }
    }
}
