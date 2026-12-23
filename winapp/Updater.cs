using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Web.Script.Serialization;

namespace DucConView
{
    public class ReleaseInfo
    {
        public string TagName;
        public string Version;
        public string DownloadUrl;
        public string AssetName;
        public string Notes;
        public bool IsNewer;
    }

    public static class Updater
    {
        public const string CurrentVersion = "2.1.1";

        static Updater()
        {
            // Force TLS 1.2 for GitHub API on .NET Framework 4.x
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls; }
            catch { }
        }

        public static ReleaseInfo CheckLatest(string repo, string token)
        {
            if (string.IsNullOrWhiteSpace(repo) || !repo.Contains("/"))
                throw new ArgumentException("Repo phải có dạng username/ten-repo");

            repo = repo.Trim().Trim('/');
            string url = "https://api.github.com/repos/" + repo + "/releases/latest";

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.UserAgent = "DucConView-Updater/" + CurrentVersion;
            req.Accept = "application/vnd.github+json";
            req.Timeout = 10000;
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers["Authorization"] = "Bearer " + token.Trim();

            string json;
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream()))
                    json = sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                if (r != null && (int)r.StatusCode == 404)
                    throw new IOException("Không tìm thấy Release nào trên GitHub (" + repo + "). Hãy tạo Release đầu tiên.");
                throw;
            }

            var js = new JavaScriptSerializer();
            var root = js.DeserializeObject(json) as Dictionary<string, object>;
            if (root == null) throw new IOException("Dữ liệu GitHub không hợp lệ");

            string tag = root.ContainsKey("tag_name") && root["tag_name"] != null ? root["tag_name"].ToString().Trim() : "";
            string body = root.ContainsKey("body") && root["body"] != null ? root["body"].ToString().Trim() : "";
            string ver = tag.TrimStart('v', 'V');

            string dlUrl = null;
            string assetName = null;
            if (root.ContainsKey("assets") && root["assets"] is IEnumerable)
            {
                foreach (object item in (IEnumerable)root["assets"])
                {
                    var a = item as Dictionary<string, object>;
                    if (a == null) continue;
                    string name = a.ContainsKey("name") && a["name"] != null ? a["name"].ToString() : "";
                    string burl = a.ContainsKey("browser_download_url") && a["browser_download_url"] != null ? a["browser_download_url"].ToString() : "";
                    string apiUrl = a.ContainsKey("url") && a["url"] != null ? a["url"].ToString() : "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        assetName = name;
                        // For private repos with token, GitHub requires downloading via API asset URL with octet-stream Accept
                        dlUrl = !string.IsNullOrWhiteSpace(token) && !string.IsNullOrEmpty(apiUrl) ? apiUrl : burl;
                        break;
                    }
                }
            }

            return new ReleaseInfo
            {
                TagName = tag,
                Version = ver,
                DownloadUrl = dlUrl,
                AssetName = assetName,
                Notes = body,
                IsNewer = CompareVersions(ver, CurrentVersion) > 0
            };
        }

        public static void DownloadAndApply(ReleaseInfo info, string token, Action<int> onProgress)
        {
            if (string.IsNullOrEmpty(info.DownloadUrl))
                throw new IOException("Bản Release " + info.TagName + " không có file DucConView.exe đính kèm.");

            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            string dir = Path.GetDirectoryName(exePath);
            string newPath = exePath + ".new";
            string batPath = Path.Combine(dir, "_ducconview_update.bat");

            var req = (HttpWebRequest)WebRequest.Create(info.DownloadUrl);
            req.UserAgent = "DucConView-Updater/" + CurrentVersion;
            req.Timeout = 30000;
            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers["Authorization"] = "Bearer " + token.Trim();
                req.Accept = "application/octet-stream";
            }

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var src = resp.GetResponseStream())
            using (var dst = File.Create(newPath))
            {
                long total = resp.ContentLength;
                long got = 0;
                byte[] buf = new byte[16384];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, n);
                    got += n;
                    if (total > 0 && onProgress != null)
                        onProgress((int)Math.Min(100, got * 100 / total));
                }
            }

            // Sanity check: PE executable starts with 'MZ' and is at least 20 KB
            var fi = new FileInfo(newPath);
            if (!fi.Exists || fi.Length < 20480)
            {
                try { File.Delete(newPath); } catch { }
                throw new IOException("File tải về bị lỗi hoặc không đầy đủ.");
            }
            byte[] magic = new byte[2];
            using (var fs = File.OpenRead(newPath)) fs.Read(magic, 0, 2);
            if (magic[0] != 'M' || magic[1] != 'Z')
            {
                try { File.Delete(newPath); } catch { }
                throw new IOException("File tải về không phải file .exe hợp lệ.");
            }

            // Write self-replacing updater batch script (waits for current process to exit, swaps exe, relaunches, self-deletes)
            string bat = "@echo off\r\n" +
                "ping 127.0.0.1 -n 2 >nul\r\n" +
                ":retry\r\n" +
                "move /y \"" + newPath + "\" \"" + exePath + "\" >nul 2>&1\r\n" +
                "if errorlevel 1 (\r\n" +
                "  ping 127.0.0.1 -n 2 >nul\r\n" +
                "  goto retry\r\n" +
                ")\r\n" +
                "start \"\" \"" + exePath + "\"\r\n" +
                "del \"%~f0\"\r\n";
            File.WriteAllText(batPath, bat);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c \"" + batPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }

        public static int CompareVersions(string a, string b)
        {
            var pa = ParseVer(a);
            var pb = ParseVer(b);
            for (int i = 0; i < 3; i++)
            {
                if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
            }
            return 0;
        }

        private static int[] ParseVer(string v)
        {
            int[] res = new int[3];
            if (string.IsNullOrWhiteSpace(v)) return res;
            string[] parts = v.Trim().TrimStart('v', 'V').Split('.');
            for (int i = 0; i < Math.Min(3, parts.Length); i++)
            {
                string digits = "";
                foreach (char c in parts[i]) { if (char.IsDigit(c)) digits += c; else break; }
                int val;
                if (int.TryParse(digits, out val)) res[i] = val;
            }
            return res;
        }
    }
}
