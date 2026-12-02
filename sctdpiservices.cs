using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SctDpiServices
{
    internal static class Program
    {
        public const string APP_VERSION = "2.2.3";
        public const string APP_BUILD_ID = "20261202_github_oss_v1";

        private static Mutex singleInstanceMutex;
        private static EventWaitHandle showWindowEvent;

        [STAThread]
        private static void Main(string[] args)
        {
            // Ensure TLS 1.2 is enabled on .NET Framework 4.x for diagnostic & VDS update HTTPS requests
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls;
            }
            catch
            {
                // Ignore on legacy runtimes without TLS 1.2 constant
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool isAutoStart = HasFlag(args, "--autostart");
            bool isMinimized = HasFlag(args, "--minimized");
            bool isUpdatedRelaunch = HasFlag(args, "--updated");

            CleanupStaleBackupExecutables();

            bool createdNew = false;
            string mutexName = @"Global\SctDpiServices_SingleInstance_Mutex";
            string eventName = @"Global\SctDpiServices_ShowWindow_Event";

            int maxAttempts = isUpdatedRelaunch ? 16 : 1;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
                }
                catch (UnauthorizedAccessException)
                {
                    mutexName = @"Local\SctDpiServices_SingleInstance_Mutex";
                    eventName = @"Local\SctDpiServices_ShowWindow_Event";
                    singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
                }

                if (createdNew || attempt == maxAttempts - 1)
                {
                    break;
                }

                if (singleInstanceMutex != null)
                {
                    singleInstanceMutex.Dispose();
                    singleInstanceMutex = null;
                }
                Thread.Sleep(250);
            }

            try
            {
                showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            }
            catch (UnauthorizedAccessException)
            {
                eventName = @"Local\SctDpiServices_ShowWindow_Event";
                showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            }

            if (!createdNew)
            {
                // Wake up existing instance window only on interactive launch
                if (!isAutoStart && showWindowEvent != null)
                {
                    try
                    {
                        showWindowEvent.Set();
                    }
                    catch
                    {
                        // Best effort wake signal
                    }
                }
                return;
            }

            SctDpiApplicationContext context = new SctDpiApplicationContext(args, isAutoStart, isMinimized, showWindowEvent);
            Application.Run(context);

            ReleaseMutexForSelfRestart();
        }

        public static void ReleaseMutexForSelfRestart()
        {
            if (singleInstanceMutex != null)
            {
                try
                {
                    singleInstanceMutex.ReleaseMutex();
                }
                catch
                {
                    // Ignore if already released
                }
                try
                {
                    singleInstanceMutex.Dispose();
                }
                catch
                {
                    // Ignore dispose error
                }
                singleInstanceMutex = null;
            }

            if (showWindowEvent != null)
            {
                try
                {
                    showWindowEvent.Dispose();
                }
                catch
                {
                    // Ignore dispose error
                }
                showWindowEvent = null;
            }
        }

        private static void CleanupStaleBackupExecutables()
        {
            try
            {
                string exePath = Application.ExecutablePath;
                string dir = Path.GetDirectoryName(exePath);
                string fileName = Path.GetFileName(exePath);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName)) return;

                string[] oldFiles = Directory.GetFiles(dir, fileName + ".old*");
                for (int i = 0; i < oldFiles.Length; i++)
                {
                    try
                    {
                        File.Delete(oldFiles[i]);
                    }
                    catch
                    {
                        // Ignore if momentarily locked
                    }
                }
            }
            catch
            {
                // Best effort cleanup
            }
        }

        public static bool HasFlag(string[] args, string flag)
        {
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    internal sealed class AppConfig
    {
        public string GoodbyeDpiDir;
        public string ActiveProfile;
        public string LastNetworkProfile;
        public bool StartMinimized;
        public string UpdateBaseUrl;

        public AppConfig()
        {
            GoodbyeDpiDir = string.Empty;
            ActiveProfile = "kablonet";
            LastNetworkProfile = "kablonet";
            StartMinimized = true;
            UpdateBaseUrl = string.Empty;
        }

        public static string GetLocalConfigPath()
        {
            string baseDir = Path.GetDirectoryName(Application.ExecutablePath);
            return Path.Combine(baseDir, "config.json");
        }

        public static string GetAppDataConfigPath()
        {
            string appDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "sctdpiservices"
            );
            return Path.Combine(appDir, "config.json");
        }

        public static string GetActiveConfigPathForRead()
        {
            string localPath = GetLocalConfigPath();
            if (File.Exists(localPath)) return localPath;

            string appDataPath = GetAppDataConfigPath();
            if (File.Exists(appDataPath)) return appDataPath;

            return localPath;
        }

        public static AppConfig Load()
        {
            AppConfig cfg = new AppConfig();
            string path = GetActiveConfigPathForRead();
            if (!File.Exists(path))
            {
                cfg.Save();
                return cfg;
            }

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);

                string dirValue = ExtractJsonString(json, "goodbyedpiDir");
                if (!string.IsNullOrEmpty(dirValue))
                {
                    cfg.GoodbyeDpiDir = dirValue;
                }

                string profileValue = ExtractJsonString(json, "activeProfile");
                if (!string.IsNullOrEmpty(profileValue))
                {
                    cfg.ActiveProfile = profileValue;
                }

                string lastNetValue = ExtractJsonString(json, "lastNetworkProfile");
                if (!string.IsNullOrEmpty(lastNetValue) && !string.Equals(lastNetValue, "paused", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.LastNetworkProfile = lastNetValue;
                }
                else if (!string.Equals(cfg.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.LastNetworkProfile = cfg.ActiveProfile;
                }

                bool? minimizedValue = ExtractJsonBool(json, "startMinimized");
                if (minimizedValue.HasValue)
                {
                    cfg.StartMinimized = minimizedValue.Value;
                }

                string updateUrlValue = ExtractJsonString(json, "updateBaseUrl");
                if (!string.IsNullOrEmpty(updateUrlValue))
                {
                    cfg.UpdateBaseUrl = updateUrlValue;
                }
            }
            catch
            {
                // Fall back to defaults on malformed config
            }

            return cfg;
        }

        public void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendFormat("  \"goodbyedpiDir\": \"{0}\",\r\n", EscapeJson(GoodbyeDpiDir));
            sb.AppendFormat("  \"activeProfile\": \"{0}\",\r\n", EscapeJson(ActiveProfile));
            sb.AppendFormat("  \"lastNetworkProfile\": \"{0}\",\r\n", EscapeJson(LastNetworkProfile));
            if (!string.IsNullOrEmpty(UpdateBaseUrl))
            {
                sb.AppendFormat("  \"updateBaseUrl\": \"{0}\",\r\n", EscapeJson(UpdateBaseUrl));
            }
            sb.AppendFormat("  \"startMinimized\": {0}\r\n", StartMinimized ? "true" : "false");
            sb.AppendLine("}");

            string content = sb.ToString();
            Encoding utf8NoBom = new UTF8Encoding(false);

            string localPath = GetLocalConfigPath();
            string appDataPath = GetAppDataConfigPath();
            string primaryPath = (!File.Exists(localPath) && File.Exists(appDataPath)) ? appDataPath : localPath;

            try
            {
                string dir = Path.GetDirectoryName(primaryPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(primaryPath, content, utf8NoBom);
            }
            catch
            {
                try
                {
                    string fallbackDir = Path.GetDirectoryName(appDataPath);
                    if (!Directory.Exists(fallbackDir))
                    {
                        Directory.CreateDirectory(fallbackDir);
                    }
                    File.WriteAllText(appDataPath, content, utf8NoBom);
                }
                catch
                {
                    // Best effort persistence
                }
            }
        }

        internal static string EscapeJson(string value)
        {
            if (value == null) return string.Empty;
            StringBuilder sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < ' ')
                        {
                            sb.Append(' ');
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }
            return sb.ToString();
        }

        private static string ExtractJsonString(string json, string key)
        {
            string pattern = "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"";
            Match match = Regex.Match(json, pattern, RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            return Regex.Unescape(match.Groups[1].Value);
        }

        private static bool? ExtractJsonBool(string json, string key)
        {
            string pattern = "\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)";
            Match match = Regex.Match(json, pattern, RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            return string.Equals(match.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class EmbeddedEngineExtractor
    {
        public static string GetExpectedExecutablePath(bool is64Bit)
        {
            string arch = is64Bit ? "x86_64" : "x86";
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"sctdpiservices\engine"
            );
            return Path.Combine(Path.Combine(root, arch), "goodbyedpi.exe");
        }

        public static string EnsureExtracted(bool is64Bit, Action<string> log)
        {
            string arch = is64Bit ? "x86_64" : "x86";
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"sctdpiservices\engine"
            );
            string targetDir = Path.Combine(root, arch);
            if (!Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            string[] files = is64Bit
                ? new string[] { "goodbyedpi.exe", "WinDivert.dll", "WinDivert64.sys" }
                : new string[] { "goodbyedpi.exe", "WinDivert.dll", "WinDivert32.sys", "WinDivert64.sys" };

            Assembly asm = Assembly.GetExecutingAssembly();
            bool extractedAny = false;

            for (int i = 0; i < files.Length; i++)
            {
                string fileName = files[i];
                string resName = "gdpi." + arch + "." + fileName;
                string destPath = Path.Combine(targetDir, fileName);

                using (Stream stream = asm.GetManifestResourceStream(resName))
                {
                    if (stream == null)
                    {
                        throw new FileNotFoundException("Gömülü motor kaynağı bulunamadı: " + resName);
                    }

                    byte[] resBytes = ReadAllBytes(stream);
                    if (FileMatchesSha256(destPath, resBytes))
                    {
                        continue;
                    }

                    WriteFileSafe(destPath, resBytes, log);
                    extractedAny = true;
                }
            }

            if (extractedAny && log != null)
            {
                log("Gömülü GoodbyeDPI motoru çıkarıldı -> " + targetDir);
            }

            return Path.Combine(targetDir, "goodbyedpi.exe");
        }

        public static string EnsureBlacklistInDirectory(string workingDir, Action<string> log)
        {
            byte[] resBytes = ReadEmbeddedBlacklistBytes();
            return WriteBlacklistFile(workingDir, "blacklist.txt", resBytes, "Alan adı listesi (blacklist.txt) güncellendi.", log);
        }

        public static string EnsureCoreBlacklistInDirectory(string workingDir, Action<string> log)
        {
            byte[] fullBytes = ReadEmbeddedBlacklistBytes();
            string fullText = Encoding.UTF8.GetString(fullBytes).TrimStart('\uFEFF');
            string[] lines = fullText.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            StringBuilder coreSb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                string domain = lines[i].Trim();
                if (string.IsNullOrEmpty(domain)) continue;
                // Exclude high-concurrency unblocked image/asset CDNs so DPI fake packets do not drop thumbnails
                if (string.Equals(domain, "rbxcdn.com", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(domain, "amazonaws.com", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(domain, "cloudfront.net", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                coreSb.Append(domain);
                coreSb.Append('\n');
            }
            byte[] coreBytes = new UTF8Encoding(false).GetBytes(coreSb.ToString());
            return WriteBlacklistFile(workingDir, "blacklist_core.txt", coreBytes, "Çekirdek alan adı listesi (blacklist_core.txt) güncellendi.", log);
        }

        private static byte[] ReadEmbeddedBlacklistBytes()
        {
            const string resName = "gdpi.blacklist.txt";
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream stream = asm.GetManifestResourceStream(resName))
            {
                if (stream == null)
                {
                    throw new FileNotFoundException("Gömülü blacklist kaynağı bulunamadı: " + resName);
                }
                return ReadAllBytes(stream);
            }
        }

        private static string WriteBlacklistFile(string workingDir, string fileName, byte[] fileBytes, string updatedLogMessage, Action<string> log)
        {
            // Prefer writing blacklist files directly into goodbyedpi's working directory
            // so C fopen("<name>", "r") never encounters non-ASCII Windows username paths.
            if (!string.IsNullOrEmpty(workingDir))
            {
                string localDest = Path.Combine(workingDir, fileName);
                try
                {
                    if (!FileMatchesSha256(localDest, fileBytes))
                    {
                        File.WriteAllBytes(localDest, fileBytes);
                        if (log != null && !string.IsNullOrEmpty(updatedLogMessage))
                        {
                            log(updatedLogMessage);
                        }
                    }
                    return fileName;
                }
                catch
                {
                    // Fall through to pure-ASCII ProgramData fallback
                }
            }

            string progDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "sctdpiservices"
            );
            if (!Directory.Exists(progDataDir))
            {
                Directory.CreateDirectory(progDataDir);
            }
            string fallbackDest = Path.Combine(progDataDir, fileName);
            if (!FileMatchesSha256(fallbackDest, fileBytes))
            {
                File.WriteAllBytes(fallbackDest, fileBytes);
            }
            return "\"" + fallbackDest + "\"";
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            byte[] buffer = new byte[stream.Length];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0) break;
                offset += read;
            }
            return buffer;
        }

        private static bool FileMatchesSha256(string filePath, byte[] expectedBytes)
        {
            if (!File.Exists(filePath)) return false;

            try
            {
                FileInfo info = new FileInfo(filePath);
                if (info.Length != expectedBytes.Length) return false;

                using (SHA256Managed sha = new SHA256Managed())
                {
                    byte[] expectedHash = sha.ComputeHash(expectedBytes);
                    using (FileStream fs = File.OpenRead(filePath))
                    {
                        byte[] actualHash = sha.ComputeHash(fs);
                        if (actualHash.Length != expectedHash.Length) return false;
                        for (int i = 0; i < actualHash.Length; i++)
                        {
                            if (actualHash[i] != expectedHash[i]) return false;
                        }
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static void WriteFileSafe(string destPath, byte[] data, Action<string> log)
        {
            try
            {
                File.WriteAllBytes(destPath, data);
            }
            catch (IOException)
            {
                TryStopWinDivertDriver(log);
                Thread.Sleep(400);
                File.WriteAllBytes(destPath, data);
            }
            catch (UnauthorizedAccessException)
            {
                TryStopWinDivertDriver(log);
                Thread.Sleep(400);
                File.WriteAllBytes(destPath, data);
            }
        }

        private static void TryStopWinDivertDriver(Action<string> log)
        {
            string[] driverNames = new string[] { "WinDivert1.4", "WinDivert" };
            for (int i = 0; i < driverNames.Length; i++)
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = "sc.exe";
                    psi.Arguments = "stop " + driverNames[i];
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    using (Process p = Process.Start(psi))
                    {
                        p.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Best effort driver unlock
                }
            }
            if (log != null)
            {
                log("Kilitli WinDivert sürücüsü güncellenmek üzere durduruldu.");
            }
        }
    }

    internal sealed class DpiProfile
    {
        public string Id;
        public string DisplayName;
        public string ShortLabel;
        public string Description;
        public string Arguments;
        public bool IsAdvanced;
        public bool IsRecommended;

        public DpiProfile(string id, string displayName, string shortLabel, string description, string arguments, bool isAdvanced, bool isRecommended)
        {
            Id = id;
            DisplayName = displayName;
            ShortLabel = shortLabel;
            Description = description;
            Arguments = arguments;
            IsAdvanced = isAdvanced;
            IsRecommended = isRecommended;
        }
    }

    internal sealed class TlsTestSummary
    {
        public int DpiPassed;
        public int DpiTotal;
        public long DpiAvgMs;
        public int GovPassed;
        public int GovTotal;
        public long GovAvgMs;
        public string TestedProfileId;
        public string TestedEngineMode;
        public bool WasProtectionActive;
        public List<string> FailedDpiNames = new List<string>();
        public List<string> FailedGovNames = new List<string>();
        public DateTime CompletedAt;
    }

    internal sealed class UpdateCheckResult
    {
        public bool Success;
        public bool UpdateAvailable;
        public string RemoteVersion = string.Empty;
        public string RemoteBuildId = string.Empty;
        public string Notes = string.Empty;
        public string ManifestBaseUrl = string.Empty;
        public string ErrorMessage = string.Empty;
        public Dictionary<string, string> Hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    internal static class SelfUpdater
    {
        private static readonly string[] DefaultBaseUrls = new string[]
        {
            "https://raw.githubusercontent.com/mrzaknafein/sctdpiservices/main/"
        };

        private static readonly string[] EmbeddedEngineResourceNames = new string[]
        {
            "gdpi.x86_64.goodbyedpi.exe",
            "gdpi.x86_64.WinDivert.dll",
            "gdpi.x86_64.WinDivert64.sys",
            "gdpi.x86.goodbyedpi.exe",
            "gdpi.x86.WinDivert.dll",
            "gdpi.x86.WinDivert32.sys",
            "gdpi.x86.WinDivert64.sys"
        };

        public static List<string> GetCandidateReleaseUrls(string configuredBaseUrl)
        {
            List<string> candidates = new List<string>();
            if (!string.IsNullOrEmpty(configuredBaseUrl))
            {
                candidates.Add(configuredBaseUrl.Trim().TrimEnd('/') + "/");
            }
            else
            {
                for (int i = 0; i < DefaultBaseUrls.Length; i++)
                {
                    candidates.Add(DefaultBaseUrls[i]);
                }
            }
            return candidates;
        }

        public static UpdateCheckResult CheckForUpdate(string configuredBaseUrl, Action<string> log)
        {
            List<string> candidates = GetCandidateReleaseUrls(configuredBaseUrl);

            string lastError = "Sunucuya ulaşılamadı.";
            for (int i = 0; i < candidates.Count; i++)
            {
                string baseUrl = candidates[i];
                string manifestUrl = baseUrl + "version.json?t=" + DateTime.UtcNow.Ticks;
                try
                {
                    byte[] rawBytes = DownloadBytes(manifestUrl, 6000);
                    string json = Encoding.UTF8.GetString(rawBytes).TrimStart('\uFEFF');

                    string remoteVer = ExtractJsonStringValue(json, "version");
                    string remoteBuildId = ExtractJsonStringValue(json, "buildId");
                    string notes = ExtractJsonStringValue(json, "notes");

                    if (string.IsNullOrEmpty(remoteVer) || string.IsNullOrEmpty(remoteBuildId))
                    {
                        lastError = "Geçersiz version.json manifesti.";
                        continue;
                    }

                    Dictionary<string, string> hashes = ParseHashesObject(json);
                    UpdateCheckResult res = new UpdateCheckResult();
                    res.Success = true;
                    res.RemoteVersion = remoteVer;
                    res.RemoteBuildId = remoteBuildId;
                    res.Notes = notes ?? string.Empty;
                    res.ManifestBaseUrl = baseUrl;
                    res.Hashes = hashes;
                    res.UpdateAvailable = IsRemoteUpdateApplicable(
                        remoteVer,
                        remoteBuildId,
                        Program.APP_VERSION,
                        Program.APP_BUILD_ID
                    );
                    return res;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (log != null)
                    {
                        log(string.Format("Güncelleme kontrol uyarısı ({0}): {1}", baseUrl, ex.Message));
                    }
                }
            }

            UpdateCheckResult fail = new UpdateCheckResult();
            fail.Success = false;
            fail.ErrorMessage = lastError;
            return fail;
        }

        public static bool DownloadAndRebuild(
            UpdateCheckResult info,
            Action<string> onProgress,
            Action<string> log,
            out string stagedExePath,
            out string stagingRootDir,
            out string errorMsg)
        {
            stagedExePath = string.Empty;
            stagingRootDir = Path.Combine(Path.GetTempPath(), "sctdpiservices_upd_" + Guid.NewGuid().ToString("N"));
            errorMsg = string.Empty;

            try
            {
                Directory.CreateDirectory(stagingRootDir);

                string cscPath = FindCscExecutable();
                if (string.IsNullOrEmpty(cscPath))
                {
                    errorMsg = "Yerel .NET C# derleyicisi (csc.exe) bulunamadı.";
                    return false;
                }

                if (onProgress != null) onProgress("Kaynak dosyalar VDS'ten indiriliyor...");

                string csUrl = info.ManifestBaseUrl + "sctdpiservices.cs?t=" + DateTime.UtcNow.Ticks;
                string blUrl = info.ManifestBaseUrl + "blacklist.txt?t=" + DateTime.UtcNow.Ticks;
                string manUrl = info.ManifestBaseUrl + "app.manifest?t=" + DateTime.UtcNow.Ticks;

                byte[] csBytes = DownloadBytes(csUrl, 15000);
                byte[] blBytes = DownloadBytes(blUrl, 10000);
                byte[] manBytes = DownloadBytes(manUrl, 10000);

                if (!VerifyExpectedHash("sctdpiservices.cs", csBytes, info.Hashes, out errorMsg)) return false;
                if (!VerifyExpectedHash("blacklist.txt", blBytes, info.Hashes, out errorMsg)) return false;
                if (!VerifyExpectedHash("app.manifest", manBytes, info.Hashes, out errorMsg)) return false;

                string csText = Encoding.UTF8.GetString(csBytes).TrimStart('\uFEFF');
                string expectedMarker = string.Format("APP_BUILD_ID = \"{0}\"", info.RemoteBuildId);
                if (csText.IndexOf(expectedMarker, StringComparison.Ordinal) < 0)
                {
                    errorMsg = "İndirilen sctdpiservices.cs içindeki APP_BUILD_ID manifest ile eşleşmiyor.";
                    return false;
                }

                string csLocalPath = Path.Combine(stagingRootDir, "sctdpiservices.cs");
                string blLocalPath = Path.Combine(stagingRootDir, "blacklist.txt");
                string manLocalPath = Path.Combine(stagingRootDir, "app.manifest");

                // Write source with UTF-8 BOM for csc.exe Turkish safety, and blacklist without BOM for C fopen
                File.WriteAllText(csLocalPath, csText, new UTF8Encoding(true));
                string blText = Encoding.UTF8.GetString(blBytes).TrimStart('\uFEFF');
                File.WriteAllText(blLocalPath, blText, new UTF8Encoding(false));
                string manText = Encoding.UTF8.GetString(manBytes).TrimStart('\uFEFF');
                File.WriteAllText(manLocalPath, manText, new UTF8Encoding(false));

                if (onProgress != null) onProgress("Gömülü motor kaynakları hazırlanıyor...");

                string resDir = Path.Combine(stagingRootDir, "res");
                Directory.CreateDirectory(resDir);

                Assembly asm = Assembly.GetExecutingAssembly();
                List<string> resourceFlags = new List<string>();
                for (int i = 0; i < EmbeddedEngineResourceNames.Length; i++)
                {
                    string resName = EmbeddedEngineResourceNames[i];
                    using (Stream s = asm.GetManifestResourceStream(resName))
                    {
                        if (s == null)
                        {
                            errorMsg = "Mevcut .exe içinde gömülü motor kaynağı eksik: " + resName;
                            return false;
                        }
                        byte[] buf = new byte[s.Length];
                        int offset = 0;
                        while (offset < buf.Length)
                        {
                            int n = s.Read(buf, offset, buf.Length - offset);
                            if (n <= 0) break;
                            offset += n;
                        }
                        string resFile = Path.Combine(resDir, resName);
                        File.WriteAllBytes(resFile, buf);
                        resourceFlags.Add(string.Format("/resource:\"{0}\",{1}", resFile, resName));
                    }
                }
                resourceFlags.Add(string.Format("/resource:\"{0}\",gdpi.blacklist.txt", blLocalPath));

                if (onProgress != null) onProgress("Yerel csc.exe ile derleniyor...");

                string outExe = Path.Combine(stagingRootDir, "sctdpiservices_new.exe");
                StringBuilder argSb = new StringBuilder();
                argSb.Append("/nologo /optimize+ /codepage:65001 /utf8output /target:winexe /platform:anycpu ");
                argSb.AppendFormat("/out:\"{0}\" ", outExe);
                argSb.AppendFormat("/win32manifest:\"{0}\" ", manLocalPath);
                argSb.Append("/r:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll ");
                for (int i = 0; i < resourceFlags.Count; i++)
                {
                    argSb.Append(resourceFlags[i]);
                    argSb.Append(" ");
                }
                argSb.AppendFormat("\"{0}\"", csLocalPath);

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = cscPath;
                psi.Arguments = argSb.ToString();
                psi.WorkingDirectory = stagingRootDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;

                string stdout;
                string stderr;
                int exitCode;
                using (Process cscProc = Process.Start(psi))
                {
                    stdout = cscProc.StandardOutput.ReadToEnd();
                    stderr = cscProc.StandardError.ReadToEnd();
                    cscProc.WaitForExit(30000);
                    exitCode = cscProc.ExitCode;
                }

                if (exitCode != 0 || !File.Exists(outExe))
                {
                    string compilerOut = string.IsNullOrEmpty(stderr) ? stdout : stderr;
                    if (log != null)
                    {
                        log("csc.exe derleme hatası: " + compilerOut);
                    }
                    errorMsg = "Derleme hatası (kod " + exitCode + "). Detaylar için loglara bakın.";
                    return false;
                }

                stagedExePath = outExe;
                if (log != null)
                {
                    log("Yeni sürüm yerel csc.exe ile başarıyla derlendi -> " + outExe);
                }
                return true;
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                if (log != null)
                {
                    log("Güncelleme hazırlama hatası: " + ex.Message);
                }
                return false;
            }
        }

        public static bool SwapAndPrepareRelaunch(string stagedExePath, Action<string> log, out string errorMsg)
        {
            errorMsg = string.Empty;
            string currentExe = Application.ExecutablePath;
            string backupExe = currentExe + ".old";

            try
            {
                if (File.Exists(backupExe))
                {
                    try
                    {
                        File.Delete(backupExe);
                    }
                    catch
                    {
                        backupExe = currentExe + ".old." + DateTime.UtcNow.Ticks;
                    }
                }

                File.Move(currentExe, backupExe);
                try
                {
                    File.Copy(stagedExePath, currentExe, true);
                }
                catch (Exception copyEx)
                {
                    try
                    {
                        if (!File.Exists(currentExe) && File.Exists(backupExe))
                        {
                            File.Move(backupExe, currentExe);
                        }
                    }
                    catch
                    {
                        // Best effort rollback
                    }
                    errorMsg = "Yeni .exe kopyalanamadı: " + copyEx.Message;
                    return false;
                }

                if (log != null)
                {
                    log("Çalıştırılabilir dosya güncellendi, yeniden başlatılıyor...");
                }
                return true;
            }
            catch (Exception ex)
            {
                errorMsg = "Dosya değişimi başarısız (yazma izni veya kilit): " + ex.Message;
                return false;
            }
        }

        private static string FindCscExecutable()
        {
            string[] paths = new string[]
            {
                @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
                @"C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
            };
            for (int i = 0; i < paths.Length; i++)
            {
                if (File.Exists(paths[i])) return paths[i];
            }
            return null;
        }

        private static byte[] DownloadBytes(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;
            req.UserAgent = "sctdpiservices-updater/" + Program.APP_VERSION;
            req.Headers.Add("Cache-Control", "no-cache");

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int read;
                while ((read = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }

        private static bool VerifyExpectedHash(string assetName, byte[] data, Dictionary<string, string> hashes, out string errorMsg)
        {
            errorMsg = string.Empty;
            string expected;
            if (hashes == null || !hashes.TryGetValue(assetName, out expected) || string.IsNullOrEmpty(expected))
            {
                errorMsg = string.Format("Manifest içinde {0} için SHA-256 doğrulama özeti eksik.", assetName);
                return false;
            }

            string actual = ComputeSha256Hex(data);
            if (!string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                errorMsg = string.Format("{0} SHA-256 doğrulaması başarısız! (Beklenen: {1}, İndirilen: {2})", assetName, expected, actual);
                return false;
            }
            return true;
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256Managed sha = new SHA256Managed())
            {
                byte[] hash = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        internal static bool IsRemoteUpdateApplicable(string remoteVer, string remoteBuildId, string localVer, string localBuildId)
        {
            int cmp = CompareVersionStrings(remoteVer, localVer);
            if (cmp < 0)
            {
                return false;
            }
            if (cmp > 0)
            {
                return true;
            }
            return !string.Equals(remoteBuildId, localBuildId, StringComparison.OrdinalIgnoreCase);
        }

        private static int CompareVersionStrings(string leftVer, string rightVer)
        {
            int[] left = ParseVersionParts(leftVer);
            int[] right = ParseVersionParts(rightVer);
            int maxLen = Math.Max(left.Length, right.Length);
            for (int i = 0; i < maxLen; i++)
            {
                int lv = i < left.Length ? left[i] : 0;
                int rv = i < right.Length ? right[i] : 0;
                if (lv < rv) return -1;
                if (lv > rv) return 1;
            }
            return 0;
        }

        private static int[] ParseVersionParts(string ver)
        {
            if (string.IsNullOrEmpty(ver)) return new int[] { 0 };
            string trimmed = ver.Trim();
            if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(1).Trim();
            }
            string[] tokens = trimmed.Split('.', '-', '_');
            List<int> nums = new List<int>();
            for (int i = 0; i < tokens.Length; i++)
            {
                Match m = Regex.Match(tokens[i], "^(\\d+)");
                if (m.Success)
                {
                    int val;
                    if (int.TryParse(m.Groups[1].Value, out val))
                    {
                        nums.Add(val);
                    }
                }
                else if (nums.Count > 0)
                {
                    break;
                }
            }
            return nums.Count > 0 ? nums.ToArray() : new int[] { 0 };
        }

        internal static string ExtractJsonStringValue(string json, string key)
        {
            string pattern = "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"";
            Match m = Regex.Match(json, pattern, RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return Regex.Unescape(m.Groups[1].Value);
        }

        private static Dictionary<string, string> ParseHashesObject(string json)
        {
            Dictionary<string, string> dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Match block = Regex.Match(json, "\"hashes\"\\s*:\\s*\\{([^}]*)\\}", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (!block.Success) return dict;

            MatchCollection entries = Regex.Matches(block.Groups[1].Value, "\"((?:\\\\.|[^\"\\\\])+)\"\\s*:\\s*\"([a-fA-F0-9]{64})\"");
            for (int i = 0; i < entries.Count; i++)
            {
                string key = Regex.Unescape(entries[i].Groups[1].Value);
                string val = entries[i].Groups[2].Value.ToLowerInvariant();
                dict[key] = val;
            }
            return dict;
        }
    }

    internal static class RobloxCacheHelper
    {
        public static void ClearSafeImageCaches(out int deletedFiles, out int lockedFiles)
        {
            deletedFiles = 0;
            lockedFiles = 0;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData)) return;

            string robloxRoot = Path.Combine(localAppData, "Roblox");
            if (!Directory.Exists(robloxRoot)) return;

            // Clean ONLY transient image/HTTP/WebView2 caches; preserve Cookies, Login Data, Local Storage, and game versions.
            string[] safeCacheDirs = new string[]
            {
                Path.Combine(robloxRoot, "http"),
                Path.Combine(Path.Combine(Path.Combine(Path.Combine(robloxRoot, "UniversalApp"), "WebView2"), "EBWebView"), Path.Combine("Default", "Cache")),
                Path.Combine(Path.Combine(Path.Combine(Path.Combine(robloxRoot, "UniversalApp"), "WebView2"), "EBWebView"), Path.Combine("Default", "Code Cache")),
                Path.Combine(Path.Combine(Path.Combine(Path.Combine(robloxRoot, "UniversalApp"), "WebView2"), "EBWebView"), Path.Combine("Default", "GPUCache"))
            };

            for (int i = 0; i < safeCacheDirs.Length; i++)
            {
                ClearDirectoryContentsSafely(safeCacheDirs[i], ref deletedFiles, ref lockedFiles);
            }
        }

        private static void ClearDirectoryContentsSafely(string dirPath, ref int deletedFiles, ref int lockedFiles)
        {
            if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) return;

            try
            {
                string[] files = Directory.GetFiles(dirPath);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        File.Delete(files[i]);
                        deletedFiles++;
                    }
                    catch
                    {
                        lockedFiles++;
                    }
                }
            }
            catch
            {
                lockedFiles++;
            }

            try
            {
                string[] subDirs = Directory.GetDirectories(dirPath);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    ClearDirectoryContentsSafely(subDirs[i], ref deletedFiles, ref lockedFiles);
                    try
                    {
                        if (Directory.GetFiles(subDirs[i]).Length == 0 && Directory.GetDirectories(subDirs[i]).Length == 0)
                        {
                            Directory.Delete(subDirs[i], false);
                        }
                    }
                    catch
                    {
                        // Ignore locked subfolders
                    }
                }
            }
            catch
            {
                // Ignore enumeration error on transient cache dirs
            }
        }
    }

    internal sealed class DiagnosticSubmitResult
    {
        public bool Success;
        public bool NotDeployedOnServer;
        public string ReportId = string.Empty;
        public string PayloadJson = string.Empty;
        public string ErrorMessage = string.Empty;
    }

    internal static class DiagnosticsReporter
    {
        public static DiagnosticSubmitResult SubmitReport(
            string configuredUpdateBaseUrl,
            string profileId,
            string engineMode,
            string testSummary,
            List<string> logs)
        {
            DiagnosticSubmitResult res = new DiagnosticSubmitResult();
            string payloadJson = BuildReportJson(profileId, engineMode, testSummary, logs);
            res.PayloadJson = payloadJson;

            List<string> releaseUrls = SelfUpdater.GetCandidateReleaseUrls(configuredUpdateBaseUrl);
            List<string> reportEndpoints = new List<string>();
            for (int i = 0; i < releaseUrls.Count; i++)
            {
                try
                {
                    Uri u = new Uri(releaseUrls[i]);
                    string host = (u.Host ?? string.Empty).ToLowerInvariant();
                    if (host == "raw.githubusercontent.com" || host == "github.com" || host.EndsWith(".githubusercontent.com"))
                    {
                        continue;
                    }
                    string authorityRoot = u.GetLeftPart(UriPartial.Authority).TrimEnd('/');
                    string endpoint = authorityRoot + "/api/dpi-diagnostics/report";
                    if (!reportEndpoints.Contains(endpoint))
                    {
                        reportEndpoints.Add(endpoint);
                    }
                }
                catch
                {
                    // Skip malformed custom URL
                }
            }

            if (reportEndpoints.Count == 0)
            {
                res.ErrorMessage = "Uzak tanı sunucusu yapılandırılmadı";
                return res;
            }

            byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
            string lastError = "Sunucuya ulaşılamadı.";
            bool saw404 = false;

            for (int i = 0; i < reportEndpoints.Count; i++)
            {
                string endpoint = reportEndpoints[i];
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(endpoint);
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.ContentLength = payloadBytes.Length;
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
                    req.UserAgent = "sctdpiservices-diag/" + Program.APP_VERSION;

                    using (Stream reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(payloadBytes, 0, payloadBytes.Length);
                    }

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string respBody = sr.ReadToEnd();
                        string reportId = SelfUpdater.ExtractJsonStringValue(respBody, "reportId");
                        res.Success = true;
                        res.ReportId = !string.IsNullOrEmpty(reportId) ? reportId : "ok";
                        return res;
                    }
                }
                catch (WebException wex)
                {
                    HttpWebResponse errResp = wex.Response as HttpWebResponse;
                    if (errResp != null)
                    {
                        int code = (int)errResp.StatusCode;
                        errResp.Close();
                        if (code == 404)
                        {
                            saw404 = true;
                            lastError = "VDS tanı ucu henüz güncellenmedi (HTTP 404).";
                        }
                        else
                        {
                            lastError = "Sunucu hatası (HTTP " + code + ").";
                        }
                    }
                    else
                    {
                        lastError = wex.Message;
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }

            res.NotDeployedOnServer = saw404;
            res.ErrorMessage = lastError;
            return res;
        }

        private static string BuildReportJson(string profileId, string engineMode, string testSummary, List<string> logs)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{");
            sb.AppendFormat("\"version\":\"{0}\",", AppConfig.EscapeJson(Program.APP_VERSION));
            sb.AppendFormat("\"buildId\":\"{0}\",", AppConfig.EscapeJson(Program.APP_BUILD_ID));
            sb.AppendFormat("\"profileId\":\"{0}\",", AppConfig.EscapeJson(profileId));
            sb.AppendFormat("\"machineLabel\":\"{0}\",", AppConfig.EscapeJson(Environment.MachineName));
            sb.AppendFormat(
                "\"osVersion\":\"{0}\",",
                AppConfig.EscapeJson(Environment.OSVersion.VersionString + (Environment.Is64BitOperatingSystem ? " (x64)" : " (x86)"))
            );
            sb.AppendFormat("\"engineMode\":\"{0}\",", AppConfig.EscapeJson(engineMode));
            sb.AppendFormat("\"testSummary\":\"{0}\",", AppConfig.EscapeJson(testSummary));
            sb.Append("\"logs\":[");
            if (logs != null)
            {
                int startIdx = Math.Max(0, logs.Count - 120);
                bool first = true;
                for (int i = startIdx; i < logs.Count; i++)
                {
                    string line = logs[i];
                    if (string.IsNullOrEmpty(line)) continue;
                    if (!first) sb.Append(",");
                    sb.AppendFormat("\"{0}\"", AppConfig.EscapeJson(line));
                    first = false;
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static List<string> CollectEnvironmentDiagnostics(bool dpiRunning, int dpiPid, string exePath)
        {
            List<string> envLines = new List<string>();
            envLines.Add(CollectAdapterDnsSummary());
            envLines.Add(CollectSecurityAndDriverSummary());
            envLines.Add(CollectProxyAndHostsSummary());
            envLines.Add(CollectEngineRuntimeSummary(dpiRunning, dpiPid, exePath));
            return envLines;
        }

        private static string CollectAdapterDnsSummary()
        {
            try
            {
                List<string> nicSummaries = new List<string>();
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    IPInterfaceProperties props = nic.GetIPProperties();
                    if (props == null) continue;

                    List<string> dnsList = new List<string>();
                    IPAddressCollection dnsAddrs = props.DnsAddresses;
                    for (int j = 0; j < dnsAddrs.Count; j++)
                    {
                        dnsList.Add(dnsAddrs[j].ToString());
                    }
                    if (dnsList.Count == 0 && props.GatewayAddresses.Count == 0) continue;

                    bool hasV6Gw = false;
                    for (int g = 0; g < props.GatewayAddresses.Count; g++)
                    {
                        if (props.GatewayAddresses[g].Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                        {
                            hasV6Gw = true;
                            break;
                        }
                    }

                    string shortName = nic.Name;
                    if (shortName.Length > 24) shortName = shortName.Substring(0, 24);
                    nicSummaries.Add(string.Format(
                        "{0}(DNS:[{1}],v6GW:{2})",
                        shortName,
                        dnsList.Count > 0 ? string.Join(",", dnsList.ToArray()) : "-",
                        hasV6Gw ? "1" : "0"
                    ));
                    if (nicSummaries.Count >= 3) break;
                }

                string autoDoh = "-";
                try
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters", false))
                    {
                        if (key != null)
                        {
                            object val = key.GetValue("EnableAutoDoh");
                            if (val != null) autoDoh = Convert.ToString(val);
                        }
                    }
                }
                catch
                {
                    // Ignore registry read error
                }

                string joined = nicSummaries.Count > 0 ? string.Join(" | ", nicSummaries.ToArray()) : "Aktif ag yok";
                return ClipDiagLine("[env-dns] AutoDoH=" + autoDoh + " | " + joined);
            }
            catch (Exception ex)
            {
                return ClipDiagLine("[env-dns] okunamadi: " + ex.Message);
            }
        }

        private static string CollectSecurityAndDriverSummary()
        {
            List<string> foundProcs = new List<string>();
            string[] watchProcs = new string[]
            {
                "avp", "avpui", "winws", "goodbyedpi", "byedpi", "warp-svc", "Cloudflare WARP", "AdguardSvc", "egui", "bdagent"
            };
            try
            {
                Process[] procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        string pName = p.ProcessName;
                        for (int w = 0; w < watchProcs.Length; w++)
                        {
                            if (string.Equals(pName, watchProcs[w], StringComparison.OrdinalIgnoreCase))
                            {
                                string tag = string.Format("{0}({1})", pName, p.Id);
                                if (!foundProcs.Contains(tag)) foundProcs.Add(tag);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible process
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch
            {
                // Ignore process enumeration error
            }

            List<string> foundServices = new List<string>();
            string[] watchSvcKeys = new string[]
            {
                "GoodbyeDPI", "WinDivert", "WinDivert1.4", "WinDivert14", "winws", "CloudflareWARP", "AVP", "KLIF", "klhk", "AdGuard Service"
            };
            for (int i = 0; i < watchSvcKeys.Length; i++)
            {
                try
                {
                    using (RegistryKey sk = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + watchSvcKeys[i], false))
                    {
                        if (sk != null)
                        {
                            object startObj = sk.GetValue("Start");
                            string startVal = startObj != null ? Convert.ToString(startObj) : "?";
                            foundServices.Add(watchSvcKeys[i] + "(Start=" + startVal + ")");
                        }
                    }
                }
                catch
                {
                    // Ignore restricted service key
                }
            }

            return ClipDiagLine(string.Format(
                "[env-sec] Procs:[{0}] | SvcKeys:[{1}]",
                foundProcs.Count > 0 ? string.Join(",", foundProcs.ToArray()) : "-",
                foundServices.Count > 0 ? string.Join(",", foundServices.ToArray()) : "-"
            ));
        }

        private static string CollectProxyAndHostsSummary()
        {
            string proxyInfo = "Yok";
            try
            {
                IWebProxy defProxy = WebRequest.DefaultWebProxy;
                if (defProxy != null)
                {
                    Uri testUri = new Uri("https://discord.com/app");
                    Uri resolved = defProxy.GetProxy(testUri);
                    if (resolved != null && !string.Equals(resolved.Host, testUri.Host, StringComparison.OrdinalIgnoreCase))
                    {
                        proxyInfo = resolved.AbsoluteUri;
                    }
                }
            }
            catch
            {
                proxyInfo = "Hata";
            }

            List<string> hostMatches = new List<string>();
            try
            {
                string hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
                if (File.Exists(hostsPath))
                {
                    string[] lines = File.ReadAllLines(hostsPath, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string t = lines[i].Trim();
                        if (string.IsNullOrEmpty(t) || t.StartsWith("#", StringComparison.Ordinal)) continue;
                        string lower = t.ToLowerInvariant();
                        if (lower.IndexOf("discord", StringComparison.Ordinal) >= 0 ||
                            lower.IndexOf("roblox", StringComparison.Ordinal) >= 0 ||
                            lower.IndexOf("rbxcdn", StringComparison.Ordinal) >= 0)
                        {
                            hostMatches.Add(t);
                            if (hostMatches.Count >= 4) break;
                        }
                    }
                }
            }
            catch
            {
                // Ignore hosts read failure
            }

            return ClipDiagLine(string.Format(
                "[env-net] Proxy={0} | HostsMatches:[{1}]",
                proxyInfo,
                hostMatches.Count > 0 ? string.Join("; ", hostMatches.ToArray()) : "-"
            ));
        }

        private static string CollectEngineRuntimeSummary(bool dpiRunning, int dpiPid, string exePath)
        {
            string workDir = !string.IsNullOrEmpty(exePath) ? Path.GetDirectoryName(exePath) : string.Empty;
            bool hasExe = !string.IsNullOrEmpty(exePath) && File.Exists(exePath);
            bool hasBl = !string.IsNullOrEmpty(workDir) && File.Exists(Path.Combine(workDir, "blacklist.txt"));
            bool hasCoreBl = !string.IsNullOrEmpty(workDir) && File.Exists(Path.Combine(workDir, "blacklist_core.txt"));
            return ClipDiagLine(string.Format(
                "[env-gdpi] Running={0} PID={1} ExeExists={2} BL={3} CoreBL={4}",
                dpiRunning ? "1" : "0",
                dpiPid,
                hasExe ? "1" : "0",
                hasBl ? "1" : "0",
                hasCoreBl ? "1" : "0"
            ));
        }

        private static string ClipDiagLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return string.Empty;
            return line.Length > 280 ? line.Substring(0, 280) : line;
        }
    }

    internal static class TaskSchedulerHelper
    {
        public const string TaskName = "sctdpiservices";

        public static bool IsAutoStartEnabled()
        {
            try
            {
                string output;
                int code = RunSchtasks(string.Format("/Query /TN \"{0}\" /XML", TaskName), out output);
                if (code != 0) return false;

                // Self-healing: if executable path changed, update the scheduled task silently
                string currentExe = Application.ExecutablePath;
                if (!string.IsNullOrEmpty(output) && output.IndexOf(currentExe, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    SetAutoStartEnabled(true);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool SetAutoStartEnabled(bool enabled)
        {
            if (!enabled)
            {
                string output;
                int code = RunSchtasks(string.Format("/Delete /TN \"{0}\" /F", TaskName), out output);
                return code == 0 || !TaskExists();
            }

            string exePath = Application.ExecutablePath;
            string workDir = Path.GetDirectoryName(exePath);
            string userId = WindowsIdentity.GetCurrent().Name;

            string xml = BuildTaskXml(userId, exePath, workDir);
            string tempXmlPath = Path.Combine(Path.GetTempPath(), "sctdpiservices_task_" + Guid.NewGuid().ToString("N") + ".xml");

            try
            {
                File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);
                string output;
                int code = RunSchtasks(string.Format("/Create /TN \"{0}\" /XML \"{1}\" /F", TaskName, tempXmlPath), out output);
                return code == 0;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempXmlPath))
                    {
                        File.Delete(tempXmlPath);
                    }
                }
                catch
                {
                    // Ignore temp cleanup failure
                }
            }
        }

        private static bool TaskExists()
        {
            string output;
            return RunSchtasks(string.Format("/Query /TN \"{0}\"", TaskName), out output) == 0;
        }

        private static string BuildTaskXml(string userId, string exePath, string workDir)
        {
            string escUser = SecurityElement.Escape(userId);
            string escExe = SecurityElement.Escape(exePath);
            string escDir = SecurityElement.Escape(workDir);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <RegistrationInfo>");
            sb.AppendLine("    <Description>sctdpiservices - GoodbyeDPI Kablonet Sistem Tepsisi Servisi</Description>");
            sb.AppendLine("  </RegistrationInfo>");
            sb.AppendLine("  <Triggers>");
            sb.AppendLine("    <LogonTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendFormat("      <UserId>{0}</UserId>\r\n", escUser);
            sb.AppendLine("    </LogonTrigger>");
            sb.AppendLine("  </Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            sb.AppendFormat("      <UserId>{0}</UserId>\r\n", escUser);
            sb.AppendLine("      <LogonType>InteractiveToken</LogonType>");
            sb.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
            sb.AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>");
            sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            sb.AppendLine("    <IdleSettings>");
            sb.AppendLine("      <StopOnIdleEnd>false</StopOnIdleEnd>");
            sb.AppendLine("      <RestartOnIdle>false</RestartOnIdle>");
            sb.AppendLine("    </IdleSettings>");
            sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("    <Hidden>false</Hidden>");
            sb.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            sb.AppendLine("    <WakeToRun>false</WakeToRun>");
            sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            sb.AppendLine("    <Priority>5</Priority>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec>");
            sb.AppendFormat("      <Command>{0}</Command>\r\n", escExe);
            sb.AppendLine("      <Arguments>--autostart</Arguments>");
            sb.AppendFormat("      <WorkingDirectory>{0}</WorkingDirectory>\r\n", escDir);
            sb.AppendLine("    </Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            return sb.ToString();
        }

        private static int RunSchtasks(string arguments, out string output)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "schtasks.exe";
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            using (Process p = Process.Start(psi))
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(10000);
                output = string.IsNullOrEmpty(stdout) ? stderr : stdout;
                return p.ExitCode;
            }
        }
    }

    internal sealed class SctDpiApplicationContext : ApplicationContext
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private readonly AppConfig config;
        private readonly List<DpiProfile> profiles;
        private readonly EventWaitHandle showWindowEvent;
        private readonly NotifyIcon trayIcon;
        private readonly ContextMenuStrip trayMenu;
        private readonly MainForm controlForm;

        private readonly ToolStripMenuItem statusHeaderItem;
        private readonly ToolStripMenuItem toggleProtectionMenuItem;
        private readonly Dictionary<string, ToolStripMenuItem> profileMenuItems;
        private readonly ToolStripMenuItem restartMenuItem;
        private readonly ToolStripMenuItem tlsTestMenuItem;
        private readonly ToolStripMenuItem checkUpdateMenuItem;
        private readonly ToolStripMenuItem autoStartMenuItem;

        private readonly object processLock = new object();
        private readonly object logLock = new object();
        private readonly List<string> recentLogHistory = new List<string>();
        private Process dpiProcess;
        private bool isIntentionalStop;
        private bool isExitingApplication;
        private bool hasShownHideBalloon;
        private bool isRunningTlsTest;
        private bool isCheckingUpdate;
        private bool isApplyingUpdate;
        private bool isSendingDiagReport;
        private bool updateBannerDismissed;
        private string updateProgressMessage = string.Empty;
        private string updateUpToDateMessage = string.Empty;
        private string updateErrorMessage = string.Empty;
        private UpdateCheckResult latestUpdateResult;
        private System.Windows.Forms.Timer updateCheckTimer;
        private TlsTestSummary lastTestSummary;
        private int crashCountInWindow;
        private DateTime crashWindowStart = DateTime.UtcNow;
        private Icon currentTrayIcon;
        private Icon formBrandIcon;
        private volatile bool listenerRunning = true;
        private Thread wakeListenerThread;

        public SctDpiApplicationContext(string[] args, bool isAutoStart, bool isMinimized, EventWaitHandle showEvent)
        {
            config = AppConfig.Load();
            showWindowEvent = showEvent;
            profileMenuItems = new Dictionary<string, ToolStripMenuItem>(StringComparer.OrdinalIgnoreCase);

            profiles = new List<DpiProfile>();
            profiles.Add(new DpiProfile(
                "kablonet",
                "Ev İnterneti (Varsayılan)",
                "Ev İnterneti",
                "TurkNet ve genel sabit internet hatları için önerilen mod",
                "-f 2 --set-ttl 5 --max-payload -q --dns-addr 1.1.1.1 --dns-port 53 --dnsv6-addr 2606:4700:4700::1111 --dnsv6-port 53",
                false,
                true
            ));
            profiles.Add(new DpiProfile(
                "turktelekom",
                "Türk Telekom Altyapısı",
                "Türk Telekom",
                "Türk Telekom, Netspeed ve Millenicom • -6 + Görsel CDN Korumalı",
                "-6 -q --dns-addr 208.67.222.222 --dns-port 5353 --dnsv6-addr 2620:119:35::35 --dnsv6-port 5353 --blacklist {BLACKLIST_CORE}",
                false,
                false
            ));
            profiles.Add(new DpiProfile(
                "superonline",
                "Turkcell Superonline",
                "Superonline",
                "Superonline fiber/ADSL • Akıllı liste, -6 + düşük TTL",
                "-6 --set-ttl 3 -q --dns-addr 77.88.8.8 --dns-port 1253 --dnsv6-addr 2a02:6b8::feed:0ff --dnsv6-port 1253 --blacklist {BLACKLIST}",
                false,
                false
            ));
            profiles.Add(new DpiProfile(
                "hotspot",
                "Mobil Hotspot / Diğer Ağlar",
                "Mobil Hotspot",
                "Telefon interneti (Turkcell / Vodafone / TT Mobil) • Akıllı liste",
                "-f 2 -e 2 --native-frag --reverse-frag --wrong-seq --max-payload -q --dns-addr 208.67.222.222 --dns-port 5353 --dnsv6-addr 2620:119:35::35 --dnsv6-port 5353 --blacklist {BLACKLIST}",
                false,
                false
            ));
            profiles.Add(new DpiProfile(
                "turktelekom_sni",
                "Türk Telekom (Görsel / Sıralı SNI)",
                "TT (SNI + Görsel)",
                "Eksik resimler varsa: sıralı SNI bölme + tam liste + çift sahte paket",
                "-p -f 2 -e 2 --frag-by-sni --native-frag --wrong-seq --wrong-chksum --max-payload -q --dns-addr 208.67.222.222 --dns-port 5353 --dnsv6-addr 2620:119:35::35 --dnsv6-port 5353 --blacklist {BLACKLIST}",
                true,
                false
            ));
            profiles.Add(new DpiProfile(
                "turktelekom_fake",
                "Türk Telekom (Güçlü Fake / Yandex)",
                "TT (Fake + Yandex)",
                "OpenDNS/eksik resim takılırsa: 1-byte TLS bölme + sahte paket + Yandex DNS",
                "-5 -e 1 -q --fake-gen 5 --fake-from-hex 160301FFFF01FFFFFF0303594F5552204144564552544953454D454E542048455245202D202431302F6D6F000000000009000000050003000000 --dns-addr 77.88.8.8 --dns-port 1253 --dnsv6-addr 2a02:6b8::feed:0ff --dnsv6-port 1253 --blacklist {BLACKLIST_CORE}",
                true,
                false
            ));
            profiles.Add(new DpiProfile(
                "turktelekom_ttl3",
                "Türk Telekom (Düşük TTL -3 Yedek)",
                "TT (Düşük TTL -3)",
                "Eski modemlerde -6 tutmazsa düşük TTL=3 + OpenDNS (:5353)",
                "-5 --set-ttl 3 -q --dns-addr 208.67.222.222 --dns-port 5353 --dnsv6-addr 2620:119:35::35 --dnsv6-port 5353 --blacklist {BLACKLIST_CORE}",
                true,
                false
            ));
            profiles.Add(new DpiProfile(
                "superonline_alt",
                "Superonline Alternatif (DNS'siz / -6)",
                "Superonline (-6)",
                "Tarayıcıda Güvenli DNS (DoH) açıksa veya düşük TTL tutmazsa",
                "-6 -q --blacklist {BLACKLIST}",
                true,
                false
            ));
            profiles.Add(new DpiProfile(
                "superonline_agresif",
                "Tam Trafik Güçlendirilmiş (-5)",
                "Tam Trafik (-5)",
                "Liste dışı siteler dahil tam trafik (-5 + Yandex IPv4/IPv6)",
                "-5 --set-ttl 5 -q --dns-addr 77.88.8.8 --dns-port 1253 --dnsv6-addr 2a02:6b8::feed:0ff --dnsv6-port 1253",
                true,
                false
            ));
            profiles.Add(new DpiProfile(
                "kablonet_agresif",
                "Ev İnterneti (Güçlendirilmiş -e 2)",
                "Ev Güçlendirilmiş",
                "Normal ev modunda açılmayan siteler için alternatif (-e 2)",
                "-f 2 -e 2 --set-ttl 5 --reverse-frag --max-payload -q --dns-addr 208.67.222.222 --dns-port 5353 --dnsv6-addr 2620:119:35::35 --dnsv6-port 5353",
                true,
                false
            ));
            profiles.Add(new DpiProfile(
                "any_country",
                "Tam Trafik Evrensel (-9)",
                "Evrensel (-9)",
                "Diğer ISS ve yurtdışı bağlantılar için tam trafik evrensel mod",
                "-9 -q --dns-addr 208.67.222.222 --dns-port 5353 --dnsv6-addr 2620:119:35::35 --dnsv6-port 5353",
                true,
                false
            ));

            if (!string.Equals(config.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase) &&
                GetProfileById(config.ActiveProfile) == null)
            {
                config.ActiveProfile = "kablonet";
                config.LastNetworkProfile = "kablonet";
                config.Save();
            }

            if (GetProfileById(config.LastNetworkProfile) == null)
            {
                config.LastNetworkProfile = "kablonet";
                config.Save();
            }

            formBrandIcon = CreateStatusIcon(Color.FromArgb(16, 185, 129));
            controlForm = new MainForm(this, profiles, formBrandIcon);
            IntPtr forceHandle = controlForm.Handle;
            if (forceHandle == IntPtr.Zero)
            {
                // Accessed solely to guarantee HWND creation on the UI thread
            }

            trayMenu = new ContextMenuStrip();
            statusHeaderItem = new ToolStripMenuItem("sctdpiservices — Başlatılıyor...");
            statusHeaderItem.Enabled = false;
            trayMenu.Items.Add(statusHeaderItem);
            trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem openPanelItem = new ToolStripMenuItem("Kontrol Panelini Aç");
            openPanelItem.Font = new Font(openPanelItem.Font, FontStyle.Bold);
            openPanelItem.Click += delegate { ShowControlWindow(); };
            trayMenu.Items.Add(openPanelItem);

            toggleProtectionMenuItem = new ToolStripMenuItem("Korumayı Kapat (Duraklat)");
            toggleProtectionMenuItem.Click += delegate { ToggleProtection(); };
            trayMenu.Items.Add(toggleProtectionMenuItem);

            ToolStripMenuItem profilesRootItem = new ToolStripMenuItem("Ağ Profili");
            bool addedAdvancedSeparator = false;
            for (int i = 0; i < profiles.Count; i++)
            {
                DpiProfile prof = profiles[i];
                if (prof.IsAdvanced && !addedAdvancedSeparator)
                {
                    profilesRootItem.DropDownItems.Add(new ToolStripSeparator());
                    addedAdvancedSeparator = true;
                }
                ToolStripMenuItem pItem = new ToolStripMenuItem(prof.DisplayName);
                string capturedId = prof.Id;
                pItem.Click += delegate { SelectProfile(capturedId); };
                profileMenuItems[prof.Id] = pItem;
                profilesRootItem.DropDownItems.Add(pItem);
            }
            trayMenu.Items.Add(profilesRootItem);

            restartMenuItem = new ToolStripMenuItem("Korumayı Yenile");
            restartMenuItem.Click += delegate { RestartGoodbyeDpi(); };
            trayMenu.Items.Add(restartMenuItem);

            tlsTestMenuItem = new ToolStripMenuItem("Bağlantıyı Test Et");
            tlsTestMenuItem.Click += delegate { RunTlsDiagnosticAsync(true); };
            trayMenu.Items.Add(tlsTestMenuItem);

            checkUpdateMenuItem = new ToolStripMenuItem("Güncellemeleri Kontrol Et");
            checkUpdateMenuItem.Click += delegate { CheckForUpdatesAsync(true); };
            trayMenu.Items.Add(checkUpdateMenuItem);

            trayMenu.Items.Add(new ToolStripSeparator());

            autoStartMenuItem = new ToolStripMenuItem("Bilgisayar Açılışında Başlat");
            autoStartMenuItem.CheckOnClick = false;
            autoStartMenuItem.Click += delegate { ToggleAutoStart(); };
            trayMenu.Items.Add(autoStartMenuItem);

            trayMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Korumayı Kapatıp Çık");
            exitItem.Click += delegate { ExitApplication(); };
            trayMenu.Items.Add(exitItem);

            trayIcon = new NotifyIcon();
            trayIcon.ContextMenuStrip = trayMenu;
            trayIcon.Visible = true;
            trayIcon.MouseUp += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    ToggleControlWindowFromTray();
                }
            };
            SetTrayTooltip("sctdpiservices — Başlatılıyor...");
            SetTrayIconColor(Color.FromArgb(245, 158, 11));

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionEnding += OnSessionEnding;

            StartWakeListener();
            SyncAutoStartUi();

            AppendLog(string.Format("sctdpiservices başlatıldı (Mod: {0}).", isAutoStart ? "Otomatik Başlangıç" : "Manuel"));

            // Clean any unmanaged orphan goodbyedpi processes before taking ownership
            KillOrphanGoodbyeDpiProcesses();

            if (!string.Equals(config.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase))
            {
                StartGoodbyeDpi();
            }
            else
            {
                AppendLog("Koruma duraklatılmış durumda kayıtlı. GoodbyeDPI başlatılmadı.");
                UpdateUiState();
            }

            if (!isAutoStart && !isMinimized)
            {
                ShowControlWindow();
            }
            else if (isMinimized)
            {
                ShowBalloon("sctdpiservices", "Sistem tepsisinde çalışıyor. Panel için tepsi ikonuna tıklayın.", ToolTipIcon.Info);
            }

            updateCheckTimer = new System.Windows.Forms.Timer();
            updateCheckTimer.Interval = 6 * 60 * 60 * 1000;
            updateCheckTimer.Tick += delegate { CheckForUpdatesAsync(false); };
            updateCheckTimer.Start();

            if (Program.HasFlag(args, "--updated"))
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(1500);
                    if (!isExitingApplication)
                    {
                        ClearRobloxCachesAndDnsSync(false);
                    }
                });
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(4000);
                if (!isExitingApplication)
                {
                    CheckForUpdatesAsync(false);
                }
            });
        }

        public AppConfig Config
        {
            get { return config; }
        }

        public bool IsDpiRunning
        {
            get
            {
                lock (processLock)
                {
                    return dpiProcess != null && !dpiProcess.HasExited;
                }
            }
        }

        public bool IsPaused
        {
            get { return string.Equals(config.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase); }
        }

        public DpiProfile GetProfileById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < profiles.Count; i++)
            {
                if (string.Equals(profiles[i].Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return profiles[i];
                }
            }
            return null;
        }

        public DpiProfile GetEffectiveNetworkProfile()
        {
            DpiProfile active = GetProfileById(config.ActiveProfile);
            if (active != null) return active;

            DpiProfile last = GetProfileById(config.LastNetworkProfile);
            if (last != null) return last;

            return profiles[0];
        }

        private string cachedResolvedExePath;

        public string ResolveGoodbyeDpiExecutable()
        {
            return ResolveGoodbyeDpiExecutable(false);
        }

        public string ResolveGoodbyeDpiExecutable(bool allowExtract)
        {
            string archFolder = Environment.Is64BitOperatingSystem ? "x86_64" : "x86";

            // 1. User-configured external directory (e.g. existing local config.json)
            if (!string.IsNullOrEmpty(config.GoodbyeDpiDir))
            {
                string configuredArch = Path.Combine(Path.Combine(config.GoodbyeDpiDir, archFolder), "goodbyedpi.exe");
                if (IsValidEngineFolder(configuredArch)) return configuredArch;

                string configuredX86 = Path.Combine(Path.Combine(config.GoodbyeDpiDir, "x86"), "goodbyedpi.exe");
                if (IsValidEngineFolder(configuredX86)) return configuredX86;
            }

            // 2. Portable folder placed right next to sctdpiservices.exe
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            string[] localRoots = new string[]
            {
                Path.Combine(exeDir, "goodbyedpi"),
                Path.Combine(exeDir, "engine"),
                exeDir
            };
            for (int i = 0; i < localRoots.Length; i++)
            {
                string localCandidate = Path.Combine(Path.Combine(localRoots[i], archFolder), "goodbyedpi.exe");
                if (IsValidEngineFolder(localCandidate)) return localCandidate;
            }

            // 3. Embedded single-exe extraction to %LocalAppData%\sctdpiservices\engine
            if (!string.IsNullOrEmpty(cachedResolvedExePath) && IsValidEngineFolder(cachedResolvedExePath))
            {
                return cachedResolvedExePath;
            }

            if (allowExtract)
            {
                try
                {
                    cachedResolvedExePath = EmbeddedEngineExtractor.EnsureExtracted(Environment.Is64BitOperatingSystem, AppendLog);
                    return cachedResolvedExePath;
                }
                catch (Exception ex)
                {
                    AppendLog("HATA: Gömülü motor çıkarılamadı -> " + ex.Message);
                }
            }

            return EmbeddedEngineExtractor.GetExpectedExecutablePath(Environment.Is64BitOperatingSystem);
        }

        private static bool IsValidEngineFolder(string goodbyedpiExePath)
        {
            if (string.IsNullOrEmpty(goodbyedpiExePath) || !File.Exists(goodbyedpiExePath)) return false;
            string dir = Path.GetDirectoryName(goodbyedpiExePath);
            return File.Exists(Path.Combine(dir, "WinDivert.dll"));
        }

        public void ToggleControlWindowFromTray()
        {
            if (controlForm == null || controlForm.IsDisposed) return;

            if (controlForm.Visible && controlForm.WasRecentlyActiveForTrayToggle())
            {
                HideControlWindowToTray();
                return;
            }

            ShowControlWindow();
        }

        public void ShowControlWindow()
        {
            if (controlForm == null || controlForm.IsDisposed) return;

            if (controlForm.InvokeRequired)
            {
                try
                {
                    controlForm.BeginInvoke(new MethodInvoker(ShowControlWindow));
                }
                catch
                {
                    // Ignore if shutting down
                }
                return;
            }

            SyncAutoStartUi();
            UpdateUiState();
            controlForm.PrepareShowNearTray();

            if (!controlForm.Visible)
            {
                controlForm.Show();
            }
            if (controlForm.WindowState == FormWindowState.Minimized)
            {
                controlForm.WindowState = FormWindowState.Normal;
            }
            controlForm.Activate();
            controlForm.BringToFront();
        }

        public void HideControlWindowToTray()
        {
            if (controlForm == null || controlForm.IsDisposed) return;
            controlForm.Hide();

            if (!hasShownHideBalloon)
            {
                hasShownHideBalloon = true;
                ShowBalloon("sctdpiservices", "Pencere gizlendi. Koruma sistem tepsisinde çalışmaya devam ediyor.", ToolTipIcon.Info);
            }
        }

        public bool IsExitingApplication
        {
            get { return isExitingApplication; }
        }

        public void ToggleProtection()
        {
            if (IsDpiRunning || !IsPaused)
            {
                StopToPaused();
            }
            else
            {
                DpiProfile target = GetEffectiveNetworkProfile();
                SelectProfile(target.Id);
            }
        }

        public void SelectProfile(string profileId)
        {
            if (string.Equals(profileId, "paused", StringComparison.OrdinalIgnoreCase))
            {
                StopToPaused();
                return;
            }

            DpiProfile profile = GetProfileById(profileId);
            if (profile == null) return;

            config.ActiveProfile = profile.Id;
            config.LastNetworkProfile = profile.Id;
            config.Save();
            AppendLog(string.Format("Ağ profili seçildi: {0}", profile.DisplayName));

            RestartGoodbyeDpi();
            UpdateUiState();
        }

        public void SwitchProfileAndTest(string profileId)
        {
            SelectProfile(profileId);
            ThreadPool.QueueUserWorkItem(delegate
            {
                // Give WinDivert/GoodbyeDPI a brief moment to attach before running TLS check
                Thread.Sleep(550);
                if (!isExitingApplication)
                {
                    RunOnUiThread(delegate
                    {
                        RunTlsDiagnosticAsync(false);
                    });
                }
            });
        }

        public void RestartGoodbyeDpi()
        {
            if (string.Equals(config.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase))
            {
                DpiProfile target = GetEffectiveNetworkProfile();
                config.ActiveProfile = target.Id;
                config.LastNetworkProfile = target.Id;
                config.Save();
            }

            StopGoodbyeDpi();
            KillOrphanGoodbyeDpiProcesses();
            StartGoodbyeDpi();
        }

        public void StopToPaused()
        {
            if (!string.Equals(config.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase))
            {
                DpiProfile current = GetProfileById(config.ActiveProfile);
                if (current != null)
                {
                    config.LastNetworkProfile = current.Id;
                }
            }

            config.ActiveProfile = "paused";
            config.Save();
            StopGoodbyeDpi();
            AppendLog("Koruma duraklatıldı (goodbyedpi.exe durduruldu).");
            UpdateUiState();
        }

        public void ToggleAutoStart()
        {
            bool current = TaskSchedulerHelper.IsAutoStartEnabled();
            bool target = !current;
            bool success = TaskSchedulerHelper.SetAutoStartEnabled(target);

            if (success)
            {
                AppendLog(target
                    ? "Windows açılışında UAC'siz otomatik başlatma etkinleştirildi (Görev Zamanlayıcısı)."
                    : "Windows açılışında otomatik başlatma devre dışı bırakıldı.");
            }
            else
            {
                AppendLog("HATA: Görev Zamanlayıcısı kaydı güncellenemedi. Yönetici yetkisini kontrol edin.");
            }

            SyncAutoStartUi();
        }

        public void SetAutoStartFromToggle(bool desiredState)
        {
            bool current = TaskSchedulerHelper.IsAutoStartEnabled();
            if (current == desiredState) return;
            ToggleAutoStart();
        }

        public void RunTlsDiagnosticAsync(bool showTrayBalloon)
        {
            if (isRunningTlsTest)
            {
                AppendLog("Bağlantı testi zaten çalışıyor, lütfen bekleyin...");
                return;
            }

            isRunningTlsTest = true;
            UpdateUiState();
            AppendLog("--- Bağlantı Testi Başlatıldı ---");

            string testedProfileId = config.ActiveProfile;
            DpiProfile testedProfObj = GetProfileById(testedProfileId);
            string testedEngineMode = testedProfObj != null ? testedProfObj.Arguments : string.Empty;
            bool wasActive = IsDpiRunning;

            ThreadPool.QueueUserWorkItem(delegate
            {
                string[] targets = new string[]
                {
                    "https://gemini.google.com",
                    "https://www.gstatic.com/generate_204",
                    "https://discord.com/app",
                    "https://cdn.discordapp.com/",
                    "https://media.discordapp.net/",
                    "https://clientsettings.roblox.com/v2/client-version/WindowsPlayer",
                    "https://clientsettingscdn.roblox.com/v2/client-version/WindowsPlayer",
                    "https://thumbnails.roblox.com/v1/games/icons?universeIds=1&size=150x150&format=Png&isCircular=false",
                    "https://setup.rbxcdn.com/version",
                    "https://tr.rbxcdn.com/180DAY-6f23687d6e2dde20e32b4fa84dd0671b/512/512/Image/Png/noFilter",
                    "https://t0.rbxcdn.com/",
                    "https://t4.rbxcdn.com/",
                    "https://www.turkiye.gov.tr",
                    "https://www.mhrs.gov.tr",
                    "https://www.yok.gov.tr",
                    "https://www.ankara.edu.tr"
                };
                string[] labels = new string[]
                {
                    "Google Gemini",
                    "Google Static",
                    "Discord",
                    "Discord CDN",
                    "Discord Media",
                    "Roblox API",
                    "Roblox CDN",
                    "Roblox Görsel API",
                    "Roblox Setup",
                    "Roblox Görsel (tr)",
                    "Roblox Görsel (t0)",
                    "Roblox Görsel (t4)",
                    "e-Devlet",
                    "MHRS",
                    "YÖK",
                    "Ankara Üni"
                };
                bool[] isGov = new bool[]
                {
                    false, false, false, false, false, false, false, false, false, false, false, false,
                    true, true, true, true
                };

                int dpiTotalCount = 0;
                int govTotalCount = 0;
                for (int c = 0; c < isGov.Length; c++)
                {
                    if (isGov[c]) govTotalCount++;
                    else dpiTotalCount++;
                }

                TlsTestSummary summaryObj = new TlsTestSummary();
                summaryObj.DpiTotal = dpiTotalCount;
                summaryObj.GovTotal = govTotalCount;
                summaryObj.TestedProfileId = testedProfileId;
                summaryObj.TestedEngineMode = testedEngineMode;
                summaryObj.WasProtectionActive = wasActive;

                long dpiMsSum = 0;
                long govMsSum = 0;
                int totalPassed = 0;
                StringBuilder balloonSummary = new StringBuilder();

                for (int i = 0; i < targets.Length; i++)
                {
                    string url = targets[i];
                    string label = labels[i];
                    bool gov = isGov[i];
                    string host = url;
                    try
                    {
                        host = new Uri(url).Host;
                    }
                    catch
                    {
                        // Keep raw string as fallback
                    }

                    bool ok = false;
                    long dnsMs = 0;
                    long httpMs = 0;
                    long totalMs = 0;
                    string ipPreview = "-";

                    Stopwatch dnsSw = Stopwatch.StartNew();
                    bool dnsResolved = false;
                    try
                    {
                        IPAddress[] addrs = Dns.GetHostAddresses(host);
                        dnsSw.Stop();
                        dnsMs = dnsSw.ElapsedMilliseconds;
                        if (addrs != null && addrs.Length > 0)
                        {
                            dnsResolved = true;
                            List<string> ips = new List<string>();
                            for (int a = 0; a < addrs.Length && a < 2; a++)
                            {
                                ips.Add(addrs[a].ToString());
                            }
                            ipPreview = string.Join(",", ips.ToArray());
                        }
                        else
                        {
                            AppendLog(string.Format("[HATA] {0} ({1}) -> DNS boş döndü (dns:{2}ms)", label, host, dnsMs));
                        }
                    }
                    catch (Exception dnsEx)
                    {
                        dnsSw.Stop();
                        dnsMs = dnsSw.ElapsedMilliseconds;
                        AppendLog(string.Format("[HATA] {0} ({1}) -> DNS hatası: {2} (dns:{3}ms)", label, host, dnsEx.Message, dnsMs));
                    }

                    if (dnsResolved)
                    {
                        Stopwatch httpSw = Stopwatch.StartNew();
                        try
                        {
                            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                            req.Method = "GET";
                            req.Timeout = 5000;
                            req.ReadWriteTimeout = 5000;
                            req.AllowAutoRedirect = true;
                            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) sctdpiservices/2.0";

                            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                            {
                                httpSw.Stop();
                                httpMs = httpSw.ElapsedMilliseconds;
                                totalMs = dnsMs + httpMs;
                                ok = true;
                                int code = (int)resp.StatusCode;
                                AppendLog(string.Format(
                                    "[OK] {0} ({1}) -> HTTP {2} ({3} ms | dns:{4}ms [{5}], tls:{6}ms)",
                                    label, host, code, totalMs, dnsMs, ipPreview, httpMs
                                ));
                            }
                        }
                        catch (WebException wex)
                        {
                            httpSw.Stop();
                            httpMs = httpSw.ElapsedMilliseconds;
                            totalMs = dnsMs + httpMs;
                            HttpWebResponse errResp = wex.Response as HttpWebResponse;
                            if (errResp != null)
                            {
                                ok = true;
                                int code = (int)errResp.StatusCode;
                                errResp.Close();
                                AppendLog(string.Format(
                                    "[OK-TLS] {0} ({1}) -> HTTP {2} ({3} ms | dns:{4}ms [{5}], tls:{6}ms)",
                                    label, host, code, totalMs, dnsMs, ipPreview, httpMs
                                ));
                            }
                            else
                            {
                                AppendLog(string.Format(
                                    "[HATA] {0} ({1}) -> {2} ({3} ms | dns:{4}ms [{5}], tls:{6}ms)",
                                    label, host, wex.Message, totalMs, dnsMs, ipPreview, httpMs
                                ));
                            }
                        }
                        catch (Exception ex)
                        {
                            httpSw.Stop();
                            httpMs = httpSw.ElapsedMilliseconds;
                            totalMs = dnsMs + httpMs;
                            AppendLog(string.Format(
                                "[HATA] {0} ({1}) -> {2} ({3} ms | dns:{4}ms [{5}], tls:{6}ms)",
                                label, host, ex.Message, totalMs, dnsMs, ipPreview, httpMs
                            ));
                        }
                    }

                    if (ok)
                    {
                        totalPassed++;
                        if (gov)
                        {
                            summaryObj.GovPassed++;
                            govMsSum += totalMs;
                        }
                        else
                        {
                            summaryObj.DpiPassed++;
                            dpiMsSum += totalMs;
                        }
                        if (balloonSummary.Length > 0) balloonSummary.Append(", ");
                        balloonSummary.Append(string.Format("{0}: {1}ms", label, totalMs));
                    }
                    else
                    {
                        if (gov) summaryObj.FailedGovNames.Add(label);
                        else summaryObj.FailedDpiNames.Add(label);
                    }
                }

                summaryObj.DpiAvgMs = summaryObj.DpiPassed > 0 ? (dpiMsSum / summaryObj.DpiPassed) : 0;
                summaryObj.GovAvgMs = summaryObj.GovPassed > 0 ? (govMsSum / summaryObj.GovPassed) : 0;
                summaryObj.CompletedAt = DateTime.Now;

                AppendLog(string.Format("--- Test Tamamlandı: {0}/{1} Başarılı ---", totalPassed, targets.Length));

                lastTestSummary = summaryObj;
                isRunningTlsTest = false;

                RunOnUiThread(delegate
                {
                    UpdateUiState();
                    if (showTrayBalloon)
                    {
                        ToolTipIcon iconType = (totalPassed == targets.Length) ? ToolTipIcon.Info : ToolTipIcon.Warning;
                        ShowBalloon(
                            string.Format("Bağlantı Testi: {0}/{1} Açık", totalPassed, targets.Length),
                            balloonSummary.Length > 0 ? balloonSummary.ToString() : "Detaylar için kontrol panelini açın.",
                            iconType
                        );
                    }
                });
            });
        }

        public void DismissUpdateBanner()
        {
            updateBannerDismissed = true;
            updateUpToDateMessage = string.Empty;
            updateErrorMessage = string.Empty;
            UpdateUiState();
        }

        public void CheckForUpdatesAsync(bool isManual)
        {
            if (isCheckingUpdate || isApplyingUpdate || isExitingApplication) return;

            isCheckingUpdate = true;
            if (isManual)
            {
                updateBannerDismissed = false;
                updateErrorMessage = string.Empty;
                updateUpToDateMessage = string.Empty;
                AppendLog("Güncellemeler VDS üzerinden kontrol ediliyor...");
            }
            UpdateUiState();

            string configuredUrl = config.UpdateBaseUrl;
            ThreadPool.QueueUserWorkItem(delegate
            {
                UpdateCheckResult res = SelfUpdater.CheckForUpdate(configuredUrl, AppendLog);
                RunOnUiThread(delegate
                {
                    isCheckingUpdate = false;
                    if (res.Success)
                    {
                        latestUpdateResult = res;
                        updateErrorMessage = string.Empty;
                        if (res.UpdateAvailable)
                        {
                            updateBannerDismissed = false;
                            updateUpToDateMessage = string.Empty;
                            AppendLog(string.Format("Yeni sürüm bulundu: v{0} ({1})", res.RemoteVersion, res.RemoteBuildId));
                        }
                        else if (isManual)
                        {
                            updateBannerDismissed = false;
                            updateUpToDateMessage = string.Format("Uygulamanız güncel (v{0} • {1}).", Program.APP_VERSION, Program.APP_BUILD_ID);
                            AppendLog(updateUpToDateMessage);
                        }
                    }
                    else if (isManual)
                    {
                        updateBannerDismissed = false;
                        updateUpToDateMessage = string.Empty;
                        updateErrorMessage = "Güncelleme kontrolü başarısız: " + res.ErrorMessage;
                        AppendLog(updateErrorMessage);
                    }
                    UpdateUiState();
                });
            });
        }

        public void ApplyPendingUpdateAsync()
        {
            if (isApplyingUpdate || latestUpdateResult == null || !latestUpdateResult.Success || !latestUpdateResult.UpdateAvailable)
            {
                return;
            }

            isApplyingUpdate = true;
            updateBannerDismissed = false;
            updateErrorMessage = string.Empty;
            updateUpToDateMessage = string.Empty;
            updateProgressMessage = "Güncelleme hazırlanıyor...";
            UpdateUiState();

            UpdateCheckResult snapshot = latestUpdateResult;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string stagedExePath;
                string stagingDir;
                string buildErr;

                bool ok = SelfUpdater.DownloadAndRebuild(
                    snapshot,
                    delegate(string progressText)
                    {
                        RunOnUiThread(delegate
                        {
                            updateProgressMessage = progressText;
                            UpdateUiState();
                        });
                    },
                    AppendLog,
                    out stagedExePath,
                    out stagingDir,
                    out buildErr
                );

                RunOnUiThread(delegate
                {
                    if (!ok)
                    {
                        isApplyingUpdate = false;
                        updateProgressMessage = string.Empty;
                        updateErrorMessage = "Güncelleme derlenemedi: " + buildErr;
                        UpdateUiState();
                        return;
                    }

                    updateProgressMessage = "Dosya güncelleniyor ve yeniden başlatılıyor...";
                    UpdateUiState();

                    bool wasRunningBeforeSwap = !IsPaused;
                    isExitingApplication = true;
                    listenerRunning = false;

                    StopGoodbyeDpi();
                    KillOrphanGoodbyeDpiProcesses();

                    string swapErr;
                    if (!SelfUpdater.SwapAndPrepareRelaunch(stagedExePath, AppendLog, out swapErr))
                    {
                        isExitingApplication = false;
                        listenerRunning = true;
                        isApplyingUpdate = false;
                        updateProgressMessage = string.Empty;
                        updateErrorMessage = swapErr;
                        if (wasRunningBeforeSwap)
                        {
                            StartGoodbyeDpi();
                        }
                        UpdateUiState();
                        return;
                    }

                    try
                    {
                        if (!string.IsNullOrEmpty(stagingDir) && Directory.Exists(stagingDir))
                        {
                            Directory.Delete(stagingDir, true);
                        }
                    }
                    catch
                    {
                        // Ignore temp staging cleanup errors
                    }

                    try
                    {
                        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                        SystemEvents.SessionEnding -= OnSessionEnding;
                    }
                    catch
                    {
                        // Ignore event unsubscribe errors
                    }

                    if (updateCheckTimer != null)
                    {
                        updateCheckTimer.Stop();
                        updateCheckTimer.Dispose();
                        updateCheckTimer = null;
                    }

                    if (trayIcon != null)
                    {
                        trayIcon.Visible = false;
                        trayIcon.Dispose();
                    }

                    if (currentTrayIcon != null)
                    {
                        DestroyIconSafe(currentTrayIcon);
                        currentTrayIcon = null;
                    }

                    if (formBrandIcon != null)
                    {
                        DestroyIconSafe(formBrandIcon);
                        formBrandIcon = null;
                    }

                    string exeToLaunch = Application.ExecutablePath;
                    Program.ReleaseMutexForSelfRestart();

                    try
                    {
                        ProcessStartInfo relaunchPsi = new ProcessStartInfo();
                        relaunchPsi.FileName = exeToLaunch;
                        relaunchPsi.Arguments = "--updated";
                        relaunchPsi.WorkingDirectory = Path.GetDirectoryName(exeToLaunch);
                        Process.Start(relaunchPsi);
                    }
                    catch (Exception launchEx)
                    {
                        AppendLog("Yeniden başlatma uyarısı: " + launchEx.Message);
                    }

                    if (controlForm != null && !controlForm.IsDisposed)
                    {
                        controlForm.Close();
                        controlForm.Dispose();
                    }

                    ExitThread();
                });
            });
        }

        public void ExitApplication()
        {
            if (isExitingApplication) return;
            isExitingApplication = true;
            listenerRunning = false;

            AppendLog("Çıkış başlatıldı: GoodbyeDPI durduruluyor...");

            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.SessionEnding -= OnSessionEnding;
            }
            catch
            {
                // Ignore event unsubscribe errors on exit
            }

            if (showWindowEvent != null)
            {
                try { showWindowEvent.Set(); } catch { }
            }

            if (updateCheckTimer != null)
            {
                updateCheckTimer.Stop();
                updateCheckTimer.Dispose();
                updateCheckTimer = null;
            }

            StopGoodbyeDpi();
            KillOrphanGoodbyeDpiProcesses();

            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
            }

            if (currentTrayIcon != null)
            {
                DestroyIconSafe(currentTrayIcon);
                currentTrayIcon = null;
            }

            if (formBrandIcon != null)
            {
                DestroyIconSafe(formBrandIcon);
                formBrandIcon = null;
            }

            if (controlForm != null && !controlForm.IsDisposed)
            {
                controlForm.Close();
                controlForm.Dispose();
            }

            ExitThread();
        }

        private void StartGoodbyeDpi()
        {
            lock (processLock)
            {
                if (dpiProcess != null && !dpiProcess.HasExited) return;

                DpiProfile profile = GetProfileById(config.ActiveProfile);
                if (profile == null || string.IsNullOrEmpty(profile.Arguments))
                {
                    UpdateUiState();
                    return;
                }

                string exePath = ResolveGoodbyeDpiExecutable(true);
                if (!File.Exists(exePath))
                {
                    AppendLog("HATA: goodbyedpi.exe bulunamadı -> " + exePath);
                    UpdateUiState();
                    return;
                }

                string workDir = Path.GetDirectoryName(exePath);
                string resolvedArgs = profile.Arguments;
                if (resolvedArgs.IndexOf("{BLACKLIST_CORE}", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    try
                    {
                        string coreBlArg = EmbeddedEngineExtractor.EnsureCoreBlacklistInDirectory(workDir, AppendLog);
                        resolvedArgs = resolvedArgs.Replace("{BLACKLIST_CORE}", coreBlArg);
                    }
                    catch (Exception ex)
                    {
                        AppendLog("UYARI: blacklist_core.txt hazırlanamadı, tam trafik modunda başlatılıyor -> " + ex.Message);
                        resolvedArgs = resolvedArgs.Replace("--blacklist {BLACKLIST_CORE}", string.Empty).Trim();
                    }
                }
                if (resolvedArgs.IndexOf("{BLACKLIST}", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    try
                    {
                        string blArg = EmbeddedEngineExtractor.EnsureBlacklistInDirectory(workDir, AppendLog);
                        resolvedArgs = resolvedArgs.Replace("{BLACKLIST}", blArg);
                    }
                    catch (Exception ex)
                    {
                        AppendLog("UYARI: blacklist.txt hazırlanamadı, tam trafik modunda başlatılıyor -> " + ex.Message);
                        resolvedArgs = resolvedArgs.Replace("--blacklist {BLACKLIST}", string.Empty).Trim();
                    }
                }

                isIntentionalStop = false;

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exePath;
                psi.WorkingDirectory = workDir;
                psi.Arguments = resolvedArgs;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;

                try
                {
                    Process proc = new Process();
                    proc.StartInfo = psi;
                    proc.EnableRaisingEvents = true;

                    proc.OutputDataReceived += delegate(object sender, DataReceivedEventArgs ev)
                    {
                        if (!string.IsNullOrEmpty(ev.Data))
                        {
                            AppendLog("[gdpi] " + ev.Data);
                        }
                    };
                    proc.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs ev)
                    {
                        if (!string.IsNullOrEmpty(ev.Data))
                        {
                            AppendLog("[gdpi-err] " + ev.Data);
                        }
                    };
                    proc.Exited += OnDpiProcessExited;

                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    dpiProcess = proc;

                    AppendLog(string.Format("GoodbyeDPI başlatıldı (PID: {0}, Profil: {1}).", proc.Id, profile.ShortLabel));
                    AppendLog("Argümanlar: " + resolvedArgs);
                }
                catch (Exception ex)
                {
                    AppendLog("HATA: GoodbyeDPI başlatılamadı -> " + ex.Message);
                    dpiProcess = null;
                }
            }

            FlushWindowsDnsCache();
            UpdateUiState();
        }

        private void FlushWindowsDnsCache()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "ipconfig.exe";
                psi.Arguments = "/flushdns";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(1500);
                }
                AppendLog("Windows DNS önbelleği temizlendi (flushdns).");
            }
            catch
            {
                // Best effort DNS cache flush
            }
        }

        private void StopGoodbyeDpi()
        {
            lock (processLock)
            {
                isIntentionalStop = true;
                if (dpiProcess == null) return;

                try
                {
                    if (!dpiProcess.HasExited)
                    {
                        int pid = dpiProcess.Id;
                        dpiProcess.Kill();
                        dpiProcess.WaitForExit(2000);
                        AppendLog(string.Format("GoodbyeDPI durduruldu (PID: {0}).", pid));
                    }
                }
                catch (Exception ex)
                {
                    AppendLog("GoodbyeDPI durdurma uyarısı: " + ex.Message);
                }
                finally
                {
                    try { dpiProcess.Dispose(); } catch { }
                    dpiProcess = null;
                }
            }
        }

        private void KillOrphanGoodbyeDpiProcesses()
        {
            try
            {
                Process[] existing = Process.GetProcessesByName("goodbyedpi");
                for (int i = 0; i < existing.Length; i++)
                {
                    Process p = existing[i];
                    try
                    {
                        int pid = p.Id;
                        p.Kill();
                        p.WaitForExit(1500);
                        AppendLog(string.Format("Önceki/yetim goodbyedpi.exe süreci temizlendi (PID: {0}).", pid));
                    }
                    catch (Exception ex)
                    {
                        AppendLog("Yetim süreç temizleme uyarısı: " + ex.Message);
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch
            {
                // Ignore enumeration error
            }
        }

        private void OnDpiProcessExited(object sender, EventArgs e)
        {
            if (isIntentionalStop || isExitingApplication) return;

            AppendLog("UYARI: goodbyedpi.exe beklenmedik şekilde sonlandı!");

            DateTime now = DateTime.UtcNow;
            if ((now - crashWindowStart).TotalSeconds > 30)
            {
                crashWindowStart = now;
                crashCountInWindow = 0;
            }
            crashCountInWindow++;

            RunOnUiThread(delegate
            {
                UpdateUiState();
            });

            if (crashCountInWindow <= 3 && !string.Equals(config.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase))
            {
                AppendLog("Otomatik kurtarma: 1.5 saniye içinde yeniden başlatılacak...");
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(1500);
                    if (!isExitingApplication && !isIntentionalStop)
                    {
                        RunOnUiThread(delegate
                        {
                            StartGoodbyeDpi();
                        });
                    }
                });
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && !isExitingApplication)
            {
                AppendLog("Sistem uykudan uyandı. Ağ katmanı için koruma tazeleniyor...");
                if (!string.Equals(config.ActiveProfile, "paused", StringComparison.OrdinalIgnoreCase))
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(2000);
                        if (!isExitingApplication)
                        {
                            RunOnUiThread(delegate
                            {
                                RestartGoodbyeDpi();
                            });
                        }
                    });
                }
            }
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            ExitApplication();
        }

        private void StartWakeListener()
        {
            if (showWindowEvent == null) return;
            wakeListenerThread = new Thread(delegate()
            {
                while (listenerRunning)
                {
                    try
                    {
                        showWindowEvent.WaitOne();
                        if (!listenerRunning || isExitingApplication) break;
                        ShowControlWindow();
                    }
                    catch
                    {
                        break;
                    }
                }
            });
            wakeListenerThread.IsBackground = true;
            wakeListenerThread.Name = "WakeWindowListener";
            wakeListenerThread.Start();
        }

        private void SyncAutoStartUi()
        {
            bool enabled = TaskSchedulerHelper.IsAutoStartEnabled();
            RunOnUiThread(delegate
            {
                autoStartMenuItem.Checked = enabled;
                if (controlForm != null && !controlForm.IsDisposed)
                {
                    controlForm.SetAutoStartChecked(enabled);
                }
            });
        }

        private void UpdateUiState()
        {
            RunOnUiThread(delegate
            {
                DpiProfile effectiveProfile = GetEffectiveNetworkProfile();
                bool running = IsDpiRunning;
                bool paused = IsPaused;

                string statusText;
                Color iconColor;

                if (isRunningTlsTest)
                {
                    statusText = "Bağlantı Test Ediliyor...";
                    iconColor = Color.FromArgb(59, 130, 246);
                }
                else if (running && !paused)
                {
                    statusText = "Koruma Aktif (" + effectiveProfile.ShortLabel + ")";
                    iconColor = Color.FromArgb(16, 185, 129);
                }
                else if (!paused && !running)
                {
                    statusText = "Başlatılamadı / Bekleniyor";
                    iconColor = Color.FromArgb(239, 68, 68);
                }
                else
                {
                    statusText = "Koruma Kapalı";
                    iconColor = Color.FromArgb(245, 158, 11);
                }

                statusHeaderItem.Text = "sctdpiservices — " + statusText;
                toggleProtectionMenuItem.Text = (running && !paused) ? "Korumayı Kapat (Duraklat)" : "Korumayı Aç";
                SetTrayTooltip("sctdpiservices: " + statusText);
                SetTrayIconColor(iconColor);

                foreach (KeyValuePair<string, ToolStripMenuItem> kv in profileMenuItems)
                {
                    kv.Value.Checked = string.Equals(kv.Key, effectiveProfile.Id, StringComparison.OrdinalIgnoreCase);
                }

                if (checkUpdateMenuItem != null)
                {
                    bool hasNew = latestUpdateResult != null && latestUpdateResult.Success && latestUpdateResult.UpdateAvailable;
                    checkUpdateMenuItem.Text = hasNew
                        ? string.Format("Yeni Sürüm Mevcut (v{0})", latestUpdateResult.RemoteVersion)
                        : "Güncellemeleri Kontrol Et";
                }

                if (controlForm != null && !controlForm.IsDisposed)
                {
                    controlForm.UpdateState(
                        running,
                        paused,
                        isRunningTlsTest,
                        effectiveProfile,
                        ResolveGoodbyeDpiExecutable(false),
                        lastTestSummary,
                        isCheckingUpdate,
                        isApplyingUpdate,
                        updateBannerDismissed,
                        latestUpdateResult,
                        updateProgressMessage,
                        updateUpToDateMessage,
                        updateErrorMessage
                    );
                }
            });
        }

        private void SetTrayTooltip(string text)
        {
            if (trayIcon == null) return;
            if (text == null) text = "sctdpiservices";
            // NotifyIcon.Text throws ArgumentOutOfRangeException if length >= 64
            if (text.Length > 63)
            {
                text = text.Substring(0, 60) + "...";
            }
            trayIcon.Text = text;
        }

        private void SetTrayIconColor(Color color)
        {
            if (trayIcon == null) return;
            Icon newIcon = CreateStatusIcon(color);
            Icon oldIcon = currentTrayIcon;
            currentTrayIcon = newIcon;
            trayIcon.Icon = newIcon;

            if (oldIcon != null)
            {
                DestroyIconSafe(oldIcon);
            }
        }

        private static Icon CreateStatusIcon(Color accentColor)
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);

                    using (SolidBrush bgBrush = new SolidBrush(Color.FromArgb(20, 24, 36)))
                    {
                        g.FillEllipse(bgBrush, 1, 1, 30, 30);
                    }

                    using (Pen ringPen = new Pen(accentColor, 3f))
                    {
                        g.DrawEllipse(ringPen, 3, 3, 26, 26);
                    }

                    using (SolidBrush coreBrush = new SolidBrush(accentColor))
                    {
                        g.FillEllipse(coreBrush, 10, 10, 12, 12);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        private static void DestroyIconSafe(Icon icon)
        {
            if (icon == null) return;
            IntPtr handle = icon.Handle;
            icon.Dispose();
            if (handle != IntPtr.Zero)
            {
                DestroyIcon(handle);
            }
        }

        private void ShowBalloon(string title, string text, ToolTipIcon iconType)
        {
            if (trayIcon == null) return;
            trayIcon.ShowBalloonTip(3500, title, text, iconType);
        }

        public void ClearRobloxCachesAndDnsAsync(bool isManual)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                ClearRobloxCachesAndDnsSync(isManual);
            });
        }

        private void ClearRobloxCachesAndDnsSync(bool isManual)
        {
            int deletedFiles;
            int lockedFiles;
            RobloxCacheHelper.ClearSafeImageCaches(out deletedFiles, out lockedFiles);
            FlushWindowsDnsCache();

            string msg = lockedFiles > 0
                ? string.Format(
                    "Roblox görsel önbelleği temizlendi ({0} dosya silindi, {1} kilitli dosya atlandı). Tam yenileme için Roblox açıksa kapatıp tekrar deneyin.",
                    deletedFiles,
                    lockedFiles
                )
                : string.Format("Roblox görsel önbelleği ve DNS temizlendi ({0} önbellek dosyası silindi).", deletedFiles);
            AppendLog(msg);

            if (isManual)
            {
                RunOnUiThread(delegate
                {
                    if (controlForm != null && !controlForm.IsDisposed)
                    {
                        controlForm.SetCacheClearedFeedback(lockedFiles > 0 ? "Kısmi ✓" : "Temizlendi ✓");
                    }
                });
            }
        }

        public void SendDiagnosticReportAsync()
        {
            if (isSendingDiagReport || isExitingApplication) return;
            isSendingDiagReport = true;

            AppendLog("Tanı raporu hazırlanıp VDS'ye gönderiliyor...");
            RunOnUiThread(delegate
            {
                if (controlForm != null && !controlForm.IsDisposed)
                {
                    controlForm.SetDiagnosticButtonStatus("Gönderiliyor...", false);
                }
            });

            List<string> logsSnapshot;
            lock (logLock)
            {
                logsSnapshot = new List<string>(recentLogHistory);
            }

            DpiProfile activeProf = GetEffectiveNetworkProfile();
            string profileId = IsPaused ? "paused (" + activeProf.Id + ")" : activeProf.Id;
            string engineMode = activeProf != null ? activeProf.Arguments : string.Empty;
            TlsTestSummary ts = lastTestSummary;
            string summaryStr = ts == null
                ? "Bağlantı testi henüz çalıştırılmadı"
                : string.Format(
                    "TestProfil: {0} | DPI {1}/{2} ({3}ms) | Gov {4}/{5} ({6}ms) | Eksik: {7}",
                    !string.IsNullOrEmpty(ts.TestedProfileId) ? ts.TestedProfileId : "-",
                    ts.DpiPassed,
                    ts.DpiTotal,
                    ts.DpiAvgMs,
                    ts.GovPassed,
                    ts.GovTotal,
                    ts.GovAvgMs,
                    ts.FailedDpiNames.Count > 0 ? string.Join(", ", ts.FailedDpiNames.ToArray()) : "-"
                );
            string baseUrl = config.UpdateBaseUrl;
            bool dpiRunningSnapshot = false;
            int dpiPidSnapshot = 0;
            lock (processLock)
            {
                if (dpiProcess != null && !dpiProcess.HasExited)
                {
                    dpiRunningSnapshot = true;
                    dpiPidSnapshot = dpiProcess.Id;
                }
            }
            string resolvedExeSnapshot = ResolveGoodbyeDpiExecutable(false);

            ThreadPool.QueueUserWorkItem(delegate
            {
                if (ts != null)
                {
                    string testMetaLine = string.Format(
                        "[env-test] TestedProfile={0} ActiveAtTest={1} Engine={2}",
                        !string.IsNullOrEmpty(ts.TestedProfileId) ? ts.TestedProfileId : "-",
                        ts.WasProtectionActive ? "1" : "0",
                        !string.IsNullOrEmpty(ts.TestedEngineMode) ? ts.TestedEngineMode : "-"
                    );
                    logsSnapshot.Add(testMetaLine.Length > 280 ? testMetaLine.Substring(0, 280) : testMetaLine);
                }
                List<string> envDiagLines = DiagnosticsReporter.CollectEnvironmentDiagnostics(dpiRunningSnapshot, dpiPidSnapshot, resolvedExeSnapshot);
                for (int eIdx = 0; eIdx < envDiagLines.Count; eIdx++)
                {
                    if (!string.IsNullOrEmpty(envDiagLines[eIdx]))
                    {
                        logsSnapshot.Add(envDiagLines[eIdx]);
                    }
                }
                DiagnosticSubmitResult res = DiagnosticsReporter.SubmitReport(baseUrl, profileId, engineMode, summaryStr, logsSnapshot);
                RunOnUiThread(delegate
                {
                    isSendingDiagReport = false;
                    if (res.Success)
                    {
                        AppendLog(string.Format("Tanı raporu VDS'ye iletildi (Rapor ID: {0}).", res.ReportId));
                        if (controlForm != null && !controlForm.IsDisposed)
                        {
                            controlForm.SetDiagnosticButtonStatus("Gönderildi ✓", true);
                        }
                    }
                    else
                    {
                        bool copiedToClipboard = false;
                        if (!string.IsNullOrEmpty(res.PayloadJson))
                        {
                            try
                            {
                                Clipboard.SetText(res.PayloadJson);
                                copiedToClipboard = true;
                            }
                            catch
                            {
                                // Ignore clipboard errors
                            }
                        }

                        AppendLog(
                            copiedToClipboard
                                ? string.Format("Tanı raporu gönderilemedi ({0}) — rapor panoya kopyalandı.", res.ErrorMessage)
                                : string.Format("Tanı raporu gönderilemedi: {0}", res.ErrorMessage)
                        );
                        if (controlForm != null && !controlForm.IsDisposed)
                        {
                            controlForm.SetDiagnosticButtonStatus(copiedToClipboard ? "Panoya Alındı" : "Gönderilemedi", true);
                        }
                    }
                });
            });
        }

        public void AppendLog(string message)
        {
            string line = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), message);
            lock (logLock)
            {
                recentLogHistory.Add(line);
                if (recentLogHistory.Count > 150)
                {
                    recentLogHistory.RemoveAt(0);
                }
            }
            RunOnUiThread(delegate
            {
                if (controlForm != null && !controlForm.IsDisposed)
                {
                    controlForm.AppendLogLine(line);
                }
            });
        }

        private void RunOnUiThread(MethodInvoker action)
        {
            if (controlForm != null && !controlForm.IsDisposed && controlForm.IsHandleCreated)
            {
                if (controlForm.InvokeRequired)
                {
                    try
                    {
                        controlForm.BeginInvoke(action);
                    }
                    catch
                    {
                        // Ignore during teardown
                    }
                }
                else
                {
                    action();
                }
            }
        }
    }

    internal static class UiHelpers
    {
        public static GraphicsPath CreateRoundedRect(Rectangle rect, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = radius * 2;
            if (d <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }
            if (d > rect.Width) d = rect.Width;
            if (d > rect.Height) d = rect.Height;

            Rectangle arc = new Rectangle(rect.Location, new Size(d, d));
            path.AddArc(arc, 180, 90);
            arc.X = rect.Right - d;
            path.AddArc(arc, 270, 90);
            arc.Y = rect.Bottom - d;
            path.AddArc(arc, 0, 90);
            arc.X = rect.Left;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal abstract class InteractiveControlBase : Control
    {
        protected bool IsHovered;
        protected bool IsPressed;

        protected InteractiveControlBase()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true
            );
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            IsHovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            IsHovered = false;
            IsPressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && Enabled)
            {
                IsPressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (IsPressed)
            {
                IsPressed = false;
                Invalidate();
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            if (!Enabled)
            {
                IsHovered = false;
                IsPressed = false;
            }
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if ((e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) && Enabled)
            {
                e.Handled = true;
                OnClick(EventArgs.Empty);
            }
        }
    }

    internal sealed class PillButton : InteractiveControlBase
    {
        public Color NormalBackColor = Color.FromArgb(30, 36, 54);
        public Color HoverBackColor = Color.FromArgb(40, 48, 72);
        public Color PressedBackColor = Color.FromArgb(24, 29, 44);
        public Color DisabledBackColor = Color.FromArgb(24, 28, 40);

        public Color NormalBorderColor = Color.FromArgb(51, 61, 86);
        public Color HoverBorderColor = Color.FromArgb(75, 90, 125);
        public Color NormalTextColor = Color.FromArgb(226, 232, 240);
        public Color DisabledTextColor = Color.FromArgb(100, 116, 139);

        public int CornerRadius = 8;

        public PillButton(string text)
        {
            Text = text;
            BackColor = Color.Transparent;
            Font = new Font("Segoe UI", 8.6f, FontStyle.Regular);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (rect.Width <= 2 || rect.Height <= 2) return;

            Color bg = !Enabled ? DisabledBackColor : (IsPressed ? PressedBackColor : (IsHovered ? HoverBackColor : NormalBackColor));
            Color border = !Enabled ? Color.FromArgb(38, 45, 62) : (IsHovered ? HoverBorderColor : NormalBorderColor);
            Color fg = !Enabled ? DisabledTextColor : NormalTextColor;

            using (GraphicsPath path = UiHelpers.CreateRoundedRect(rect, CornerRadius))
            {
                using (SolidBrush br = new SolidBrush(bg))
                {
                    g.FillPath(br, path);
                }
                using (Pen pen = new Pen(border, 1f))
                {
                    g.DrawPath(pen, path);
                }
            }

            TextRenderer.DrawText(
                g,
                Text,
                Font,
                ClientRectangle,
                fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
            );
        }
    }

    internal sealed class HeroPowerButton : InteractiveControlBase
    {
        public int VisualState; // 0 = Paused/Off, 1 = Active, 2 = Testing, 3 = Error

        public HeroPowerButton()
        {
            BackColor = Color.Transparent;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int size = Math.Min(Width, Height);
            if (size < 20) return;

            Color accent;
            Color innerFill;
            Color haloFill;

            if (VisualState == 1)
            {
                accent = Color.FromArgb(16, 185, 129);
                innerFill = IsPressed ? Color.FromArgb(14, 90, 68) : (IsHovered ? Color.FromArgb(20, 118, 88) : Color.FromArgb(16, 102, 76));
                haloFill = Color.FromArgb(48, 16, 185, 129);
            }
            else if (VisualState == 2)
            {
                accent = Color.FromArgb(59, 130, 246);
                innerFill = Color.FromArgb(29, 78, 216);
                haloFill = Color.FromArgb(48, 59, 130, 246);
            }
            else if (VisualState == 3)
            {
                accent = Color.FromArgb(239, 68, 68);
                innerFill = IsPressed ? Color.FromArgb(90, 28, 32) : (IsHovered ? Color.FromArgb(120, 36, 40) : Color.FromArgb(100, 30, 35));
                haloFill = Color.FromArgb(45, 239, 68, 68);
            }
            else
            {
                accent = Color.FromArgb(245, 158, 11);
                innerFill = IsPressed ? Color.FromArgb(30, 36, 52) : (IsHovered ? Color.FromArgb(44, 52, 74) : Color.FromArgb(34, 41, 59));
                haloFill = IsHovered ? Color.FromArgb(40, 245, 158, 11) : Color.FromArgb(26, 148, 163, 184);
            }

            Rectangle outerHalo = new Rectangle(2, 2, size - 5, size - 5);
            using (SolidBrush haloBrush = new SolidBrush(haloFill))
            {
                g.FillEllipse(haloBrush, outerHalo);
            }

            int inset = Math.Max(6, size / 9);
            Rectangle circleRect = new Rectangle(inset, inset, size - inset * 2 - 1, size - inset * 2 - 1);
            using (SolidBrush fillBrush = new SolidBrush(innerFill))
            {
                g.FillEllipse(fillBrush, circleRect);
            }
            using (Pen ringPen = new Pen(accent, Math.Max(2f, size / 28f)))
            {
                g.DrawEllipse(ringPen, circleRect);
            }

            // Draw clean vector power glyph (arc + top bar)
            float cx = circleRect.X + circleRect.Width / 2f;
            float cy = circleRect.Y + circleRect.Height / 2f + 1f;
            float r = circleRect.Width * 0.25f;
            float stroke = Math.Max(2.4f, size / 24f);

            using (Pen glyphPen = new Pen(Color.White, stroke))
            {
                glyphPen.StartCap = LineCap.Round;
                glyphPen.EndCap = LineCap.Round;
                g.DrawArc(glyphPen, cx - r, cy - r, r * 2f, r * 2f, -52f, 284f);
                g.DrawLine(glyphPen, cx, cy - r - stroke * 0.65f, cx, cy - stroke * 0.3f);
            }
        }
    }

    internal sealed class ProfileOptionCard : InteractiveControlBase
    {
        public readonly DpiProfile Profile;
        public bool IsSelected;
        public float DpiScale = 1f;

        private readonly Font titleFont;
        private readonly Font descFont;
        private readonly Font badgeFont;

        public ProfileOptionCard(DpiProfile profile)
        {
            Profile = profile;
            BackColor = Color.Transparent;
            titleFont = new Font("Segoe UI", 9.4f, FontStyle.Bold);
            descFont = new Font("Segoe UI", 8.0f, FontStyle.Regular);
            badgeFont = new Font("Segoe UI", 7.3f, FontStyle.Bold);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                titleFont.Dispose();
                descFont.Dispose();
                badgeFont.Dispose();
            }
            base.Dispose(disposing);
        }

        private int S(int px)
        {
            return (int)Math.Round(px * DpiScale);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (rect.Width <= 4 || rect.Height <= 4) return;

            Color bg;
            Color border;

            if (IsSelected)
            {
                bg = IsHovered ? Color.FromArgb(19, 46, 40) : Color.FromArgb(15, 39, 34);
                border = Color.FromArgb(16, 185, 129);
            }
            else
            {
                bg = IsPressed ? Color.FromArgb(23, 27, 40) : (IsHovered ? Color.FromArgb(30, 36, 54) : Color.FromArgb(24, 29, 43));
                border = IsHovered ? Color.FromArgb(71, 85, 114) : Color.FromArgb(40, 48, 68);
            }

            using (GraphicsPath path = UiHelpers.CreateRoundedRect(rect, S(10)))
            {
                using (SolidBrush br = new SolidBrush(bg))
                {
                    g.FillPath(br, path);
                }
                using (Pen pen = new Pen(border, IsSelected ? 1.4f : 1f))
                {
                    g.DrawPath(pen, path);
                }
            }

            // Radio circle on left
            int radioSize = S(16);
            int radioX = S(14);
            int radioY = (Height - radioSize) / 2;
            Rectangle radioRect = new Rectangle(radioX, radioY, radioSize, radioSize);

            using (Pen rPen = new Pen(IsSelected ? Color.FromArgb(16, 185, 129) : Color.FromArgb(90, 102, 128), 1.6f))
            {
                g.DrawEllipse(rPen, radioRect);
            }

            if (IsSelected)
            {
                int dotInset = S(4);
                Rectangle dotRect = new Rectangle(radioX + dotInset, radioY + dotInset, radioSize - dotInset * 2, radioSize - dotInset * 2);
                using (SolidBrush dotBrush = new SolidBrush(Color.FromArgb(16, 185, 129)))
                {
                    g.FillEllipse(dotBrush, dotRect);
                }
            }

            int textLeft = radioX + radioSize + S(12);
            int rightReserve = S(12);

            if (Profile.IsRecommended || IsSelected)
            {
                string badgeText = IsSelected ? "SEÇİLİ" : "ÖNERİLEN";
                Size badgeSize = TextRenderer.MeasureText(g, badgeText, badgeFont);
                int badgeW = badgeSize.Width + S(12);
                int badgeH = S(20);
                Rectangle badgeRect = new Rectangle(Width - badgeW - S(12), S(7), badgeW, S(18));
                rightReserve = badgeW + S(20);

                Color badgeBg = IsSelected ? Color.FromArgb(16, 125, 92) : Color.FromArgb(30, 58, 95);
                Color badgeFg = IsSelected ? Color.FromArgb(209, 250, 229) : Color.FromArgb(147, 197, 253);

                using (GraphicsPath bPath = UiHelpers.CreateRoundedRect(badgeRect, S(6)))
                using (SolidBrush bBrush = new SolidBrush(badgeBg))
                {
                    g.FillPath(bBrush, bPath);
                }

                TextRenderer.DrawText(
                    g,
                    badgeText,
                    badgeFont,
                    badgeRect,
                    badgeFg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix
                );
            }

            int textWidth = Math.Max(40, Width - textLeft - rightReserve);
            Rectangle titleRect = new Rectangle(textLeft, S(6), textWidth, S(18));
            Rectangle descRect = new Rectangle(textLeft, S(25), Math.Max(40, Width - textLeft - S(12)), S(17));

            TextRenderer.DrawText(
                g,
                Profile.DisplayName,
                titleFont,
                titleRect,
                IsSelected ? Color.White : Color.FromArgb(226, 232, 240),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
            );

            TextRenderer.DrawText(
                g,
                Profile.Description,
                descFont,
                descRect,
                IsSelected ? Color.FromArgb(167, 243, 208) : Color.FromArgb(148, 163, 184),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
            );
        }
    }

    internal sealed class ModernToggleSwitch : InteractiveControlBase
    {
        public bool Checked;
        public float DpiScale = 1f;

        public ModernToggleSwitch()
        {
            BackColor = Color.Transparent;
        }

        private int S(int px)
        {
            return (int)Math.Round(px * DpiScale);
        }

        protected override void OnClick(EventArgs e)
        {
            Checked = !Checked;
            Invalidate();
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int trackW = Width - 2;
            int trackH = Height - 2;
            if (trackW < 16 || trackH < 10) return;

            Rectangle trackRect = new Rectangle(1, 1, trackW, trackH);
            Color trackColor = Checked
                ? (IsHovered ? Color.FromArgb(20, 204, 144) : Color.FromArgb(16, 185, 129))
                : (IsHovered ? Color.FromArgb(65, 78, 102) : Color.FromArgb(51, 61, 82));

            using (GraphicsPath path = UiHelpers.CreateRoundedRect(trackRect, trackH / 2))
            using (SolidBrush br = new SolidBrush(trackColor))
            {
                g.FillPath(br, path);
            }

            int pad = Math.Max(2, S(3));
            int thumbSize = trackH - pad * 2;
            int thumbX = Checked ? (trackRect.Right - thumbSize - pad) : (trackRect.Left + pad);
            int thumbY = trackRect.Top + pad;

            using (SolidBrush thumbBrush = new SolidBrush(Color.White))
            {
                g.FillEllipse(thumbBrush, thumbX, thumbY, thumbSize, thumbSize);
            }
        }
    }

    internal sealed class CollapsibleHeaderBar : InteractiveControlBase
    {
        public bool IsExpanded;
        public string RightBadgeText;
        public Color RightBadgeColor = Color.FromArgb(16, 185, 129);
        public float DpiScale = 1f;

        private readonly Font labelFont;
        private readonly Font badgeFont;

        public CollapsibleHeaderBar(string text)
        {
            Text = text;
            BackColor = Color.Transparent;
            labelFont = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            badgeFont = new Font("Segoe UI", 7.6f, FontStyle.Regular);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                labelFont.Dispose();
                badgeFont.Dispose();
            }
            base.Dispose(disposing);
        }

        private int S(int px)
        {
            return (int)Math.Round(px * DpiScale);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (rect.Width <= 4 || rect.Height <= 4) return;

            Color bg = IsPressed ? Color.FromArgb(22, 26, 38) : (IsHovered ? Color.FromArgb(29, 34, 50) : Color.FromArgb(22, 26, 39));
            Color border = IsHovered ? Color.FromArgb(64, 76, 104) : Color.FromArgb(38, 45, 64);

            using (GraphicsPath path = UiHelpers.CreateRoundedRect(rect, S(8)))
            {
                using (SolidBrush br = new SolidBrush(bg))
                {
                    g.FillPath(br, path);
                }
                using (Pen pen = new Pen(border, 1f))
                {
                    g.DrawPath(pen, path);
                }
            }

            string chevron = IsExpanded ? "▾" : "▸";
            string fullText = chevron + "  " + Text;

            int badgeReserved = S(10);
            if (!string.IsNullOrEmpty(RightBadgeText))
            {
                Size bSz = TextRenderer.MeasureText(g, RightBadgeText, badgeFont);
                Rectangle bRect = new Rectangle(Width - bSz.Width - S(14), 0, bSz.Width + S(4), Height);
                TextRenderer.DrawText(
                    g,
                    RightBadgeText,
                    badgeFont,
                    bRect,
                    RightBadgeColor,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix
                );
                badgeReserved = bSz.Width + S(22);
            }

            Rectangle textRect = new Rectangle(S(12), 0, Math.Max(40, Width - S(12) - badgeReserved), Height);
            TextRenderer.DrawText(
                g,
                fullText,
                labelFont,
                textRect,
                Color.FromArgb(203, 213, 225),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
            );
        }
    }

    internal sealed class RoundedCardPanel : Panel
    {
        public Color FillColor = Color.FromArgb(22, 27, 40);
        public Color BorderColor = Color.FromArgb(40, 48, 68);
        public int CornerRadius = 10;

        public RoundedCardPanel()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true
            );
            DoubleBuffered = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            if (rect.Width <= 4 || rect.Height <= 4) return;

            using (GraphicsPath path = UiHelpers.CreateRoundedRect(rect, CornerRadius))
            {
                using (SolidBrush br = new SolidBrush(FillColor))
                {
                    g.FillPath(br, path);
                }
                using (Pen pen = new Pen(BorderColor, 1f))
                {
                    g.DrawPath(pen, path);
                }
            }
        }
    }

    internal sealed class MainForm : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        private readonly SctDpiApplicationContext appContext;
        private readonly List<DpiProfile> profiles;
        private readonly float dpiScale;

        private readonly Panel headerPanel;
        private readonly Label headerTitleLabel;
        private readonly Label headerSubLabel;
        private readonly PillButton hideToTrayButton;
        private readonly PillButton exitAppButton;

        private readonly Panel bodyScrollPanel;

        private readonly RoundedCardPanel updateBannerPanel;
        private readonly Label updateBannerTitleLabel;
        private readonly Label updateBannerDescLabel;
        private readonly PillButton updateApplyButton;
        private readonly PillButton updateDismissButton;

        private readonly Panel heroCardPanel;
        private readonly HeroPowerButton heroPowerButton;
        private readonly Label heroStatusLabel;
        private readonly Label heroProfileLabel;
        private readonly Label heroHintLabel;

        private readonly Label profileSectionLabel;
        private readonly List<ProfileOptionCard> primaryCards = new List<ProfileOptionCard>();
        private readonly List<ProfileOptionCard> advancedCards = new List<ProfileOptionCard>();
        private readonly CollapsibleHeaderBar advancedProfilesToggle;

        private readonly RoundedCardPanel testCardPanel;
        private readonly Label testTitleLabel;
        private readonly PillButton runTestButton;
        private readonly Label testIdleHintLabel;
        private readonly Label testDpiRowLabel;
        private readonly Label testDpiResultLabel;
        private readonly Label testGovRowLabel;
        private readonly Label testGovResultLabel;
        private readonly Label testFailedDetailsLabel;
        private readonly RoundedCardPanel smartSuggestionPanel;
        private readonly Label smartSuggestionLabel;
        private readonly PillButton smartSuggestionButton;

        private readonly RoundedCardPanel autoStartCardPanel;
        private readonly Label autoStartTitleLabel;
        private readonly Label autoStartDescLabel;
        private readonly ModernToggleSwitch autoStartToggle;

        private readonly CollapsibleHeaderBar techDrawerToggle;
        private readonly PillButton checkUpdateButton;
        private readonly PillButton restartButton;

        private readonly RoundedCardPanel techDrawerPanel;
        private readonly Label cmdInfoLabel;
        private readonly PillButton copyCmdButton;
        private readonly TextBox logTextBox;
        private readonly PillButton sendDiagButton;
        private readonly PillButton clearCacheButton;
        private readonly PillButton clearLogButton;

        private bool isAdvancedExpanded;
        private bool isTechExpanded;
        private bool suppressAutoStartEvent;
        private bool hasCustomPosition;
        private bool isProtectionActiveState;
        private bool isPausedState;
        private bool isTestingState;
        private bool dwmRoundedApplied;
        private DpiProfile currentEffectiveProfile;
        private TlsTestSummary currentTestSummary;
        private string smartTargetActionId = string.Empty;
        private DateTime lastDeactivatedUtc = DateTime.MinValue;

        private readonly List<string> logLines = new List<string>();
        private const int MaxLogLines = 400;

        public MainForm(SctDpiApplicationContext context, List<DpiProfile> profileList, Icon brandIcon)
        {
            appContext = context;
            profiles = profileList;

            using (Graphics g = CreateGraphics())
            {
                dpiScale = Math.Max(1f, g.DpiX / 96f);
            }

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true
            );

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "sctdpiservices — İnternet Koruma Kontrolü";
            BackColor = Color.FromArgb(15, 18, 28);
            ForeColor = Color.FromArgb(230, 232, 240);
            Font = new Font("Segoe UI", 9.0f);
            ClientSize = new Size(S(440), S(560));

            if (brandIcon != null)
            {
                Icon = brandIcon;
            }

            // 1. Custom Top Header (Draggable)
            headerPanel = new Panel();
            headerPanel.BackColor = Color.FromArgb(20, 24, 38);
            headerPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Color.FromArgb(35, 42, 62), 1f))
                {
                    e.Graphics.DrawLine(pen, 0, headerPanel.Height - 1, headerPanel.Width, headerPanel.Height - 1);
                    if (!dwmRoundedApplied)
                    {
                        e.Graphics.DrawLine(pen, 0, 0, headerPanel.Width - 1, 0);
                        e.Graphics.DrawLine(pen, 0, 0, 0, headerPanel.Height - 1);
                        e.Graphics.DrawLine(pen, headerPanel.Width - 1, 0, headerPanel.Width - 1, headerPanel.Height - 1);
                    }
                }
            };
            headerPanel.MouseDown += OnHeaderMouseDown;

            headerTitleLabel = new Label();
            headerTitleLabel.Text = "sctdpiservices";
            headerTitleLabel.Font = new Font("Segoe UI", 11.2f, FontStyle.Bold);
            headerTitleLabel.ForeColor = Color.White;
            headerTitleLabel.AutoSize = true;
            headerTitleLabel.MouseDown += OnHeaderMouseDown;

            headerSubLabel = new Label();
            headerSubLabel.Text = string.Format("DPI Koruması • v{0}", Program.APP_VERSION);
            headerSubLabel.Font = new Font("Segoe UI", 7.8f);
            headerSubLabel.ForeColor = Color.FromArgb(148, 163, 184);
            headerSubLabel.AutoSize = true;
            headerSubLabel.MouseDown += OnHeaderMouseDown;

            hideToTrayButton = new PillButton("Tepsiye Gizle");
            hideToTrayButton.Font = new Font("Segoe UI", 8.0f, FontStyle.Regular);
            hideToTrayButton.NormalBackColor = Color.FromArgb(30, 36, 54);
            hideToTrayButton.HoverBackColor = Color.FromArgb(42, 50, 74);
            hideToTrayButton.Click += delegate { appContext.HideControlWindowToTray(); };

            exitAppButton = new PillButton("Kapatıp Çık");
            exitAppButton.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            exitAppButton.NormalBackColor = Color.FromArgb(58, 22, 28);
            exitAppButton.HoverBackColor = Color.FromArgb(92, 30, 38);
            exitAppButton.PressedBackColor = Color.FromArgb(75, 22, 28);
            exitAppButton.NormalBorderColor = Color.FromArgb(115, 38, 48);
            exitAppButton.HoverBorderColor = Color.FromArgb(165, 52, 64);
            exitAppButton.NormalTextColor = Color.FromArgb(254, 202, 202);
            exitAppButton.Click += delegate { appContext.ExitApplication(); };

            headerPanel.Controls.Add(headerTitleLabel);
            headerPanel.Controls.Add(headerSubLabel);
            headerPanel.Controls.Add(hideToTrayButton);
            headerPanel.Controls.Add(exitAppButton);
            Controls.Add(headerPanel);

            // 2. Scrollable Body Container
            bodyScrollPanel = new Panel();
            bodyScrollPanel.BackColor = Color.FromArgb(15, 18, 28);
            bodyScrollPanel.AutoScroll = false;
            Controls.Add(bodyScrollPanel);

            // 2.0 Conditional VDS Update Banner
            updateBannerPanel = new RoundedCardPanel();
            updateBannerPanel.BackColor = Color.FromArgb(15, 18, 28);
            updateBannerPanel.FillColor = Color.FromArgb(30, 27, 75);
            updateBannerPanel.BorderColor = Color.FromArgb(99, 102, 241);
            updateBannerPanel.CornerRadius = S(10);
            updateBannerPanel.Visible = false;

            updateBannerTitleLabel = new Label();
            updateBannerTitleLabel.Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
            updateBannerTitleLabel.ForeColor = Color.FromArgb(224, 231, 255);
            updateBannerTitleLabel.BackColor = Color.Transparent;
            updateBannerTitleLabel.AutoEllipsis = true;

            updateBannerDescLabel = new Label();
            updateBannerDescLabel.Font = new Font("Segoe UI", 7.7f, FontStyle.Regular);
            updateBannerDescLabel.ForeColor = Color.FromArgb(199, 210, 254);
            updateBannerDescLabel.BackColor = Color.Transparent;

            updateApplyButton = new PillButton("Şimdi Güncelle");
            updateApplyButton.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            updateApplyButton.NormalBackColor = Color.FromArgb(79, 70, 229);
            updateApplyButton.HoverBackColor = Color.FromArgb(99, 102, 241);
            updateApplyButton.PressedBackColor = Color.FromArgb(67, 56, 202);
            updateApplyButton.NormalBorderColor = Color.FromArgb(129, 140, 248);
            updateApplyButton.HoverBorderColor = Color.FromArgb(165, 180, 252);
            updateApplyButton.NormalTextColor = Color.White;
            updateApplyButton.Click += delegate { appContext.ApplyPendingUpdateAsync(); };

            updateDismissButton = new PillButton("×");
            updateDismissButton.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            updateDismissButton.NormalBackColor = Color.FromArgb(40, 36, 94);
            updateDismissButton.HoverBackColor = Color.FromArgb(55, 48, 122);
            updateDismissButton.NormalBorderColor = Color.FromArgb(79, 70, 229);
            updateDismissButton.NormalTextColor = Color.FromArgb(199, 210, 254);
            updateDismissButton.Click += delegate { appContext.DismissUpdateBanner(); };

            updateBannerPanel.Controls.Add(updateBannerTitleLabel);
            updateBannerPanel.Controls.Add(updateBannerDescLabel);
            updateBannerPanel.Controls.Add(updateApplyButton);
            updateBannerPanel.Controls.Add(updateDismissButton);
            bodyScrollPanel.Controls.Add(updateBannerPanel);

            // 2a. Hero Protection Card
            heroCardPanel = new Panel();
            heroCardPanel.BackColor = Color.FromArgb(15, 18, 28);
            heroCardPanel.Paint += OnPaintHeroCard;

            heroPowerButton = new HeroPowerButton();
            heroPowerButton.Click += delegate { appContext.ToggleProtection(); };

            heroStatusLabel = new Label();
            heroStatusLabel.Font = new Font("Segoe UI", 13.0f, FontStyle.Bold);
            heroStatusLabel.ForeColor = Color.White;
            heroStatusLabel.TextAlign = ContentAlignment.MiddleCenter;
            heroStatusLabel.BackColor = Color.Transparent;

            heroProfileLabel = new Label();
            heroProfileLabel.Font = new Font("Segoe UI", 8.8f, FontStyle.Regular);
            heroProfileLabel.ForeColor = Color.FromArgb(167, 243, 208);
            heroProfileLabel.TextAlign = ContentAlignment.MiddleCenter;
            heroProfileLabel.BackColor = Color.Transparent;

            heroHintLabel = new Label();
            heroHintLabel.Font = new Font("Segoe UI", 7.8f, FontStyle.Regular);
            heroHintLabel.ForeColor = Color.FromArgb(148, 163, 184);
            heroHintLabel.TextAlign = ContentAlignment.MiddleCenter;
            heroHintLabel.BackColor = Color.Transparent;

            heroCardPanel.Controls.Add(heroPowerButton);
            heroCardPanel.Controls.Add(heroStatusLabel);
            heroCardPanel.Controls.Add(heroProfileLabel);
            heroCardPanel.Controls.Add(heroHintLabel);
            bodyScrollPanel.Controls.Add(heroCardPanel);

            // 2b. Network Profiles Section
            profileSectionLabel = new Label();
            profileSectionLabel.Text = "AĞ PROFİLİ";
            profileSectionLabel.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            profileSectionLabel.ForeColor = Color.FromArgb(148, 163, 184);
            profileSectionLabel.AutoSize = true;
            bodyScrollPanel.Controls.Add(profileSectionLabel);

            for (int i = 0; i < profiles.Count; i++)
            {
                DpiProfile prof = profiles[i];
                ProfileOptionCard card = new ProfileOptionCard(prof);
                card.DpiScale = dpiScale;
                string capturedId = prof.Id;
                card.Click += delegate { appContext.SelectProfile(capturedId); };

                if (prof.IsAdvanced)
                {
                    card.Visible = false;
                    advancedCards.Add(card);
                }
                else
                {
                    primaryCards.Add(card);
                }
                bodyScrollPanel.Controls.Add(card);
            }

            advancedProfilesToggle = new CollapsibleHeaderBar("Diğer Ağ / Gelişmiş Profiller");
            advancedProfilesToggle.DpiScale = dpiScale;
            advancedProfilesToggle.Click += delegate
            {
                isAdvancedExpanded = !isAdvancedExpanded;
                advancedProfilesToggle.IsExpanded = isAdvancedExpanded;
                advancedProfilesToggle.Invalidate();
                RecalculateLayout();
            };
            bodyScrollPanel.Controls.Add(advancedProfilesToggle);

            // 2c. Connection Test Card
            testCardPanel = new RoundedCardPanel();
            testCardPanel.BackColor = Color.FromArgb(15, 18, 28);
            testCardPanel.FillColor = Color.FromArgb(22, 27, 40);
            testCardPanel.BorderColor = Color.FromArgb(40, 48, 68);
            testCardPanel.CornerRadius = S(10);

            testTitleLabel = new Label();
            testTitleLabel.Text = "Bağlantı Testi";
            testTitleLabel.Font = new Font("Segoe UI", 9.3f, FontStyle.Bold);
            testTitleLabel.ForeColor = Color.White;
            testTitleLabel.BackColor = Color.Transparent;
            testTitleLabel.AutoSize = true;

            runTestButton = new PillButton("Şimdi Test Et");
            runTestButton.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            runTestButton.NormalBackColor = Color.FromArgb(30, 58, 95);
            runTestButton.HoverBackColor = Color.FromArgb(37, 74, 122);
            runTestButton.NormalBorderColor = Color.FromArgb(59, 130, 246);
            runTestButton.HoverBorderColor = Color.FromArgb(96, 165, 250);
            runTestButton.NormalTextColor = Color.FromArgb(219, 234, 254);
            runTestButton.Click += delegate { appContext.RunTlsDiagnosticAsync(false); };

            testIdleHintLabel = new Label();
            testIdleHintLabel.Text = "Discord, Roblox ve e-Devlet/MHRS erişimini tek tıkla kontrol edin.";
            testIdleHintLabel.Font = new Font("Segoe UI", 8.2f);
            testIdleHintLabel.ForeColor = Color.FromArgb(148, 163, 184);
            testIdleHintLabel.BackColor = Color.Transparent;

            testDpiRowLabel = new Label();
            testDpiRowLabel.Text = "Discord / Roblox / Gemini:";
            testDpiRowLabel.Font = new Font("Segoe UI", 8.4f);
            testDpiRowLabel.ForeColor = Color.FromArgb(203, 213, 225);
            testDpiRowLabel.BackColor = Color.Transparent;

            testDpiResultLabel = new Label();
            testDpiResultLabel.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            testDpiResultLabel.TextAlign = ContentAlignment.MiddleRight;
            testDpiResultLabel.BackColor = Color.Transparent;

            testGovRowLabel = new Label();
            testGovRowLabel.Text = "e-Devlet / MHRS / Üni:";
            testGovRowLabel.Font = new Font("Segoe UI", 8.4f);
            testGovRowLabel.ForeColor = Color.FromArgb(203, 213, 225);
            testGovRowLabel.BackColor = Color.Transparent;

            testGovResultLabel = new Label();
            testGovResultLabel.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            testGovResultLabel.TextAlign = ContentAlignment.MiddleRight;
            testGovResultLabel.BackColor = Color.Transparent;

            testFailedDetailsLabel = new Label();
            testFailedDetailsLabel.Font = new Font("Segoe UI", 7.8f, FontStyle.Regular);
            testFailedDetailsLabel.ForeColor = Color.FromArgb(252, 165, 165);
            testFailedDetailsLabel.BackColor = Color.Transparent;
            testFailedDetailsLabel.AutoEllipsis = true;
            testFailedDetailsLabel.Visible = false;

            smartSuggestionPanel = new RoundedCardPanel();
            smartSuggestionPanel.BackColor = Color.FromArgb(22, 27, 40);
            smartSuggestionPanel.FillColor = Color.FromArgb(44, 31, 16);
            smartSuggestionPanel.BorderColor = Color.FromArgb(160, 102, 24);
            smartSuggestionPanel.CornerRadius = S(8);
            smartSuggestionPanel.Visible = false;

            smartSuggestionLabel = new Label();
            smartSuggestionLabel.Font = new Font("Segoe UI", 8.0f);
            smartSuggestionLabel.ForeColor = Color.FromArgb(253, 230, 138);
            smartSuggestionLabel.BackColor = Color.Transparent;

            smartSuggestionButton = new PillButton("Hotspot Moduna Geç");
            smartSuggestionButton.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            smartSuggestionButton.NormalBackColor = Color.FromArgb(146, 64, 14);
            smartSuggestionButton.HoverBackColor = Color.FromArgb(180, 83, 9);
            smartSuggestionButton.NormalBorderColor = Color.FromArgb(245, 158, 11);
            smartSuggestionButton.HoverBorderColor = Color.FromArgb(251, 191, 36);
            smartSuggestionButton.NormalTextColor = Color.White;
            smartSuggestionButton.Click += OnSmartSuggestionClick;

            smartSuggestionPanel.Controls.Add(smartSuggestionLabel);
            smartSuggestionPanel.Controls.Add(smartSuggestionButton);

            testCardPanel.Controls.Add(testTitleLabel);
            testCardPanel.Controls.Add(runTestButton);
            testCardPanel.Controls.Add(testIdleHintLabel);
            testCardPanel.Controls.Add(testDpiRowLabel);
            testCardPanel.Controls.Add(testDpiResultLabel);
            testCardPanel.Controls.Add(testGovRowLabel);
            testCardPanel.Controls.Add(testGovResultLabel);
            testCardPanel.Controls.Add(testFailedDetailsLabel);
            testCardPanel.Controls.Add(smartSuggestionPanel);
            bodyScrollPanel.Controls.Add(testCardPanel);

            // 2d. Auto-Start Card
            autoStartCardPanel = new RoundedCardPanel();
            autoStartCardPanel.BackColor = Color.FromArgb(15, 18, 28);
            autoStartCardPanel.FillColor = Color.FromArgb(22, 27, 40);
            autoStartCardPanel.BorderColor = Color.FromArgb(40, 48, 68);
            autoStartCardPanel.CornerRadius = S(10);

            autoStartTitleLabel = new Label();
            autoStartTitleLabel.Text = "Bilgisayar açılışında otomatik başlat";
            autoStartTitleLabel.Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
            autoStartTitleLabel.ForeColor = Color.FromArgb(226, 232, 240);
            autoStartTitleLabel.BackColor = Color.Transparent;
            autoStartTitleLabel.Cursor = Cursors.Hand;
            autoStartTitleLabel.Click += delegate
            {
                autoStartToggle.Checked = !autoStartToggle.Checked;
                if (!suppressAutoStartEvent)
                {
                    appContext.SetAutoStartFromToggle(autoStartToggle.Checked);
                }
            };

            autoStartDescLabel = new Label();
            autoStartDescLabel.Text = "UAC onayı sormadan arka planda sessizce başlar";
            autoStartDescLabel.Font = new Font("Segoe UI", 7.6f);
            autoStartDescLabel.ForeColor = Color.FromArgb(148, 163, 184);
            autoStartDescLabel.BackColor = Color.Transparent;

            autoStartToggle = new ModernToggleSwitch();
            autoStartToggle.DpiScale = dpiScale;
            autoStartToggle.Click += delegate
            {
                if (!suppressAutoStartEvent)
                {
                    appContext.SetAutoStartFromToggle(autoStartToggle.Checked);
                }
            };

            autoStartCardPanel.Controls.Add(autoStartTitleLabel);
            autoStartCardPanel.Controls.Add(autoStartDescLabel);
            autoStartCardPanel.Controls.Add(autoStartToggle);
            bodyScrollPanel.Controls.Add(autoStartCardPanel);

            // 2e. Technical Drawer Header + Quick Restart
            techDrawerToggle = new CollapsibleHeaderBar("Teknik Detaylar & Loglar");
            techDrawerToggle.DpiScale = dpiScale;
            techDrawerToggle.Click += delegate
            {
                isTechExpanded = !isTechExpanded;
                techDrawerToggle.IsExpanded = isTechExpanded;
                techDrawerToggle.Invalidate();
                RecalculateLayout();
                if (isTechExpanded)
                {
                    ScrollLogToEnd();
                }
            };

            checkUpdateButton = new PillButton("Güncelle");
            checkUpdateButton.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            checkUpdateButton.Click += delegate { appContext.CheckForUpdatesAsync(true); };

            restartButton = new PillButton("Yenile");
            restartButton.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            restartButton.Click += delegate { appContext.RestartGoodbyeDpi(); };

            bodyScrollPanel.Controls.Add(techDrawerToggle);
            bodyScrollPanel.Controls.Add(checkUpdateButton);
            bodyScrollPanel.Controls.Add(restartButton);

            // 2f. Technical Drawer Panel
            techDrawerPanel = new RoundedCardPanel();
            techDrawerPanel.BackColor = Color.FromArgb(15, 18, 28);
            techDrawerPanel.FillColor = Color.FromArgb(18, 22, 33);
            techDrawerPanel.BorderColor = Color.FromArgb(38, 45, 64);
            techDrawerPanel.CornerRadius = S(10);
            techDrawerPanel.Visible = false;

            cmdInfoLabel = new Label();
            cmdInfoLabel.Font = new Font("Consolas", 7.8f);
            cmdInfoLabel.ForeColor = Color.FromArgb(148, 163, 184);
            cmdInfoLabel.BackColor = Color.Transparent;
            cmdInfoLabel.AutoEllipsis = true;
            cmdInfoLabel.Text = "Komut: -";

            copyCmdButton = new PillButton("Kopyala");
            copyCmdButton.Font = new Font("Segoe UI", 7.6f);
            copyCmdButton.Click += delegate
            {
                try
                {
                    if (!string.IsNullOrEmpty(cmdInfoLabel.Text))
                    {
                        Clipboard.SetText(cmdInfoLabel.Text);
                        copyCmdButton.Text = "Kopyalandı";
                        copyCmdButton.Invalidate();
                    }
                }
                catch
                {
                    // Ignore clipboard errors
                }
            };

            logTextBox = new TextBox();
            logTextBox.Multiline = true;
            logTextBox.ReadOnly = true;
            logTextBox.ScrollBars = ScrollBars.Vertical;
            logTextBox.BackColor = Color.FromArgb(10, 12, 18);
            logTextBox.ForeColor = Color.FromArgb(167, 243, 208);
            logTextBox.BorderStyle = BorderStyle.FixedSingle;
            logTextBox.Font = new Font("Consolas", 8.0f);

            sendDiagButton = new PillButton("Tanı Raporu Gönder");
            sendDiagButton.Font = new Font("Segoe UI", 7.6f, FontStyle.Bold);
            sendDiagButton.NormalBackColor = Color.FromArgb(30, 58, 108);
            sendDiagButton.HoverBackColor = Color.FromArgb(37, 74, 138);
            sendDiagButton.NormalBorderColor = Color.FromArgb(59, 130, 246);
            sendDiagButton.HoverBorderColor = Color.FromArgb(96, 165, 250);
            sendDiagButton.NormalTextColor = Color.FromArgb(219, 234, 254);
            sendDiagButton.Click += delegate { appContext.SendDiagnosticReportAsync(); };

            clearCacheButton = new PillButton("Önbellek & DNS");
            clearCacheButton.Font = new Font("Segoe UI", 7.6f);
            clearCacheButton.Click += delegate { appContext.ClearRobloxCachesAndDnsAsync(true); };

            clearLogButton = new PillButton("Logu Temizle");
            clearLogButton.Font = new Font("Segoe UI", 7.6f);
            clearLogButton.Click += delegate
            {
                logLines.Clear();
                logTextBox.Clear();
            };

            techDrawerPanel.Controls.Add(cmdInfoLabel);
            techDrawerPanel.Controls.Add(copyCmdButton);
            techDrawerPanel.Controls.Add(logTextBox);
            techDrawerPanel.Controls.Add(sendDiagButton);
            techDrawerPanel.Controls.Add(clearCacheButton);
            techDrawerPanel.Controls.Add(clearLogButton);
            bodyScrollPanel.Controls.Add(techDrawerPanel);

            DisableLabelMnemonics(this);
            RecalculateLayout();
        }

        private static void DisableLabelMnemonics(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                Label lbl = c as Label;
                if (lbl != null)
                {
                    lbl.UseMnemonic = false;
                }
                if (c.HasChildren)
                {
                    DisableLabelMnemonics(c);
                }
            }
        }

        private int S(int px)
        {
            return (int)Math.Round(px * dpiScale);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyWindows11DwmChrome();
        }

        private void ApplyWindows11DwmChrome()
        {
            dwmRoundedApplied = false;
            try
            {
                int darkMode = 1;
                DwmSetWindowAttribute(Handle, 20, ref darkMode, sizeof(int));

                int roundPref = 2; // DWMWCP_ROUND
                int roundRes = DwmSetWindowAttribute(Handle, 33, ref roundPref, sizeof(int));
                dwmRoundedApplied = (roundRes == 0);

                int borderColorRef = 0x00443028; // Subtle slate border #283044 in 0x00BBGGRR
                DwmSetWindowAttribute(Handle, 34, ref borderColorRef, sizeof(int));
            }
            catch
            {
                // Graceful fallback on Windows 10 or older builds
                dwmRoundedApplied = false;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!dwmRoundedApplied)
            {
                using (Pen outerPen = new Pen(Color.FromArgb(44, 54, 80), 1f))
                {
                    e.Graphics.DrawRectangle(outerPen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
                }
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            lastDeactivatedUtc = DateTime.UtcNow;
        }

        public bool WasRecentlyActiveForTrayToggle()
        {
            if (Form.ActiveForm == this) return true;
            return (DateTime.UtcNow - lastDeactivatedUtc).TotalMilliseconds < 350;
        }

        public void PrepareShowNearTray()
        {
            if (hasCustomPosition)
            {
                Screen currentScreen = Screen.FromRectangle(Bounds);
                if (!currentScreen.WorkingArea.IntersectsWith(Bounds))
                {
                    hasCustomPosition = false;
                }
            }

            if (!hasCustomPosition)
            {
                PositionBottomRightNearTray();
            }
        }

        private void PositionBottomRightNearTray()
        {
            Screen targetScreen = Screen.FromPoint(Cursor.Position);
            Rectangle wa = targetScreen.WorkingArea;
            int margin = S(12);

            int x = wa.Right - Width - margin;
            int y = wa.Bottom - Height - margin;

            if (x < wa.Left + margin) x = wa.Left + margin;
            if (y < wa.Top + margin) y = wa.Top + margin;

            Location = new Point(x, y);
        }

        private void OnHeaderMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                hasCustomPosition = true;
                ReleaseCapture();
                SendMessage(Handle, 0xA1, 0x2, 0);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!appContext.IsExitingApplication && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                appContext.HideControlWindowToTray();
                return;
            }
            base.OnFormClosing(e);
        }

        public void SetAutoStartChecked(bool isChecked)
        {
            suppressAutoStartEvent = true;
            autoStartToggle.Checked = isChecked;
            autoStartToggle.Invalidate();
            suppressAutoStartEvent = false;
        }

        public void UpdateState(
            bool isRunning,
            bool isPaused,
            bool isTesting,
            DpiProfile effectiveProfile,
            string exePath,
            TlsTestSummary testSummary,
            bool isCheckingUpdate,
            bool isApplyingUpdate,
            bool updateBannerDismissed,
            UpdateCheckResult updateResult,
            string updateProgressMsg,
            string updateUpToDateMsg,
            string updateErrorMsg)
        {
            isProtectionActiveState = isRunning && !isPaused;
            isPausedState = isPaused;
            isTestingState = isTesting;
            currentEffectiveProfile = effectiveProfile;
            currentTestSummary = testSummary;

            if (isTesting)
            {
                heroPowerButton.VisualState = 2;
                heroStatusLabel.Text = "Bağlantı Test Ediliyor...";
                heroStatusLabel.ForeColor = Color.FromArgb(147, 197, 253);
                heroProfileLabel.Text = effectiveProfile.DisplayName;
                heroProfileLabel.ForeColor = Color.FromArgb(191, 219, 254);
                heroHintLabel.Text = "Lütfen birkaç saniye bekleyin";
            }
            else if (isRunning && !isPaused)
            {
                heroPowerButton.VisualState = 1;
                heroStatusLabel.Text = "Koruma Aktif";
                heroStatusLabel.ForeColor = Color.FromArgb(110, 231, 183);
                heroProfileLabel.Text = effectiveProfile.DisplayName;
                heroProfileLabel.ForeColor = Color.FromArgb(209, 250, 229);
                heroHintLabel.Text = "Kapatmak için güç düğmesine tıklayın";
            }
            else if (!isPaused && !isRunning)
            {
                heroPowerButton.VisualState = 3;
                heroStatusLabel.Text = "Koruma Başlatılamadı";
                heroStatusLabel.ForeColor = Color.FromArgb(252, 165, 165);
                heroProfileLabel.Text = effectiveProfile.DisplayName;
                heroProfileLabel.ForeColor = Color.FromArgb(254, 202, 202);
                heroHintLabel.Text = "Tekrar denemek için düğmeye veya Yenile'ye tıklayın";
            }
            else
            {
                heroPowerButton.VisualState = 0;
                heroStatusLabel.Text = "Koruma Kapalı";
                heroStatusLabel.ForeColor = Color.FromArgb(253, 230, 138);
                heroProfileLabel.Text = "Seçili profil: " + effectiveProfile.DisplayName;
                heroProfileLabel.ForeColor = Color.FromArgb(148, 163, 184);
                heroHintLabel.Text = "Açmak için güç düğmesine tıklayın";
            }
            heroPowerButton.Invalidate();
            heroCardPanel.Invalidate();

            bool isAdvancedActive = effectiveProfile != null && effectiveProfile.IsAdvanced;
            advancedProfilesToggle.RightBadgeText = isAdvancedActive ? ("Aktif: " + effectiveProfile.ShortLabel) : string.Empty;
            advancedProfilesToggle.Invalidate();

            for (int i = 0; i < primaryCards.Count; i++)
            {
                ProfileOptionCard card = primaryCards[i];
                card.IsSelected = effectiveProfile != null && string.Equals(card.Profile.Id, effectiveProfile.Id, StringComparison.OrdinalIgnoreCase);
                card.Invalidate();
            }

            for (int i = 0; i < advancedCards.Count; i++)
            {
                ProfileOptionCard card = advancedCards[i];
                card.IsSelected = effectiveProfile != null && string.Equals(card.Profile.Id, effectiveProfile.Id, StringComparison.OrdinalIgnoreCase);
                card.Invalidate();
            }

            runTestButton.Enabled = !isTesting;
            runTestButton.Text = isTesting ? "Test Ediliyor..." : (testSummary != null ? "Tekrar Test Et" : "Şimdi Test Et");
            runTestButton.Invalidate();

            UpdateDiagnosticsCardUi();

            if (!isPaused && effectiveProfile != null && !string.IsNullOrEmpty(effectiveProfile.Arguments))
            {
                string displayArgs = effectiveProfile.Arguments
                    .Replace("{BLACKLIST_CORE}", "blacklist_core.txt")
                    .Replace("{BLACKLIST}", "blacklist.txt");
                cmdInfoLabel.Text = string.Format("{0} {1}", Path.GetFileName(exePath), displayArgs);
            }
            else
            {
                cmdInfoLabel.Text = "(Koruma duraklatıldı — goodbyedpi.exe çalışmıyor)";
            }
            copyCmdButton.Text = "Kopyala";
            copyCmdButton.Invalidate();

            UpdateBannerUi(
                isCheckingUpdate,
                isApplyingUpdate,
                updateBannerDismissed,
                updateResult,
                updateProgressMsg,
                updateUpToDateMsg,
                updateErrorMsg
            );

            RecalculateLayout();
        }

        private void UpdateBannerUi(
            bool isCheckingUpdate,
            bool isApplyingUpdate,
            bool bannerDismissed,
            UpdateCheckResult updateResult,
            string progressMsg,
            string upToDateMsg,
            string errorMsg)
        {
            checkUpdateButton.Enabled = !isCheckingUpdate && !isApplyingUpdate;
            checkUpdateButton.Text = isCheckingUpdate ? "Kontrol..." : "Güncelle";
            checkUpdateButton.Invalidate();

            if (isApplyingUpdate)
            {
                updateBannerPanel.FillColor = Color.FromArgb(30, 27, 75);
                updateBannerPanel.BorderColor = Color.FromArgb(99, 102, 241);
                updateBannerTitleLabel.Text = "Güncelleme Uygulanıyor...";
                updateBannerTitleLabel.ForeColor = Color.FromArgb(224, 231, 255);
                updateBannerDescLabel.Text = string.IsNullOrEmpty(progressMsg) ? "Lütfen bekleyin..." : progressMsg;
                updateBannerDescLabel.ForeColor = Color.FromArgb(199, 210, 254);
                updateApplyButton.Visible = true;
                updateApplyButton.Enabled = false;
                updateApplyButton.Text = "Derleniyor...";
                updateDismissButton.Visible = false;
                updateBannerPanel.Visible = true;
            }
            else if (isCheckingUpdate)
            {
                updateBannerPanel.FillColor = Color.FromArgb(24, 30, 52);
                updateBannerPanel.BorderColor = Color.FromArgb(59, 130, 246);
                updateBannerTitleLabel.Text = "Güncellemeler Kontrol Ediliyor...";
                updateBannerTitleLabel.ForeColor = Color.FromArgb(191, 219, 254);
                updateBannerDescLabel.Text = "VDS güncelleme sunucusuna bağlanılıyor.";
                updateBannerDescLabel.ForeColor = Color.FromArgb(148, 163, 184);
                updateApplyButton.Visible = false;
                updateDismissButton.Visible = false;
                updateBannerPanel.Visible = true;
            }
            else if (!bannerDismissed && !string.IsNullOrEmpty(errorMsg))
            {
                updateBannerPanel.FillColor = Color.FromArgb(54, 22, 28);
                updateBannerPanel.BorderColor = Color.FromArgb(239, 68, 68);
                updateBannerTitleLabel.Text = "Güncelleme Hatası";
                updateBannerTitleLabel.ForeColor = Color.FromArgb(254, 202, 202);
                updateBannerDescLabel.Text = errorMsg;
                updateBannerDescLabel.ForeColor = Color.FromArgb(252, 165, 165);
                updateApplyButton.Visible = false;
                updateDismissButton.Visible = true;
                updateBannerPanel.Visible = true;
            }
            else if (!bannerDismissed && updateResult != null && updateResult.Success && updateResult.UpdateAvailable)
            {
                updateBannerPanel.FillColor = Color.FromArgb(30, 27, 75);
                updateBannerPanel.BorderColor = Color.FromArgb(129, 140, 248);
                updateBannerTitleLabel.Text = string.Format("Yeni Sürüm Mevcut: v{0}", updateResult.RemoteVersion);
                updateBannerTitleLabel.ForeColor = Color.FromArgb(224, 231, 255);
                updateBannerDescLabel.Text = !string.IsNullOrEmpty(updateResult.Notes)
                    ? updateResult.Notes
                    : "Kaynak kod indirilip yerel csc.exe ile derlenecek.";
                updateBannerDescLabel.ForeColor = Color.FromArgb(199, 210, 254);
                updateApplyButton.Visible = true;
                updateApplyButton.Enabled = true;
                updateApplyButton.Text = "Şimdi Güncelle";
                updateDismissButton.Visible = true;
                updateBannerPanel.Visible = true;
            }
            else if (!bannerDismissed && !string.IsNullOrEmpty(upToDateMsg))
            {
                updateBannerPanel.FillColor = Color.FromArgb(15, 39, 34);
                updateBannerPanel.BorderColor = Color.FromArgb(16, 185, 129);
                updateBannerTitleLabel.Text = "Güncel Sürüm";
                updateBannerTitleLabel.ForeColor = Color.FromArgb(167, 243, 208);
                updateBannerDescLabel.Text = upToDateMsg;
                updateBannerDescLabel.ForeColor = Color.FromArgb(209, 250, 229);
                updateApplyButton.Visible = false;
                updateDismissButton.Visible = true;
                updateBannerPanel.Visible = true;
            }
            else
            {
                updateBannerPanel.Visible = false;
            }
            updateBannerPanel.Invalidate();
        }

        private void UpdateDiagnosticsCardUi()
        {
            if (currentTestSummary == null)
            {
                testIdleHintLabel.Visible = true;
                testDpiRowLabel.Visible = false;
                testDpiResultLabel.Visible = false;
                testGovRowLabel.Visible = false;
                testGovResultLabel.Visible = false;
                testFailedDetailsLabel.Visible = false;
                smartSuggestionPanel.Visible = false;
                smartTargetActionId = string.Empty;
                return;
            }

            testIdleHintLabel.Visible = false;
            testDpiRowLabel.Visible = true;
            testDpiResultLabel.Visible = true;
            testGovRowLabel.Visible = true;
            testGovResultLabel.Visible = true;

            if (currentTestSummary.DpiPassed == currentTestSummary.DpiTotal)
            {
                testDpiResultLabel.Text = string.Format("✓ Açık ({0}/{1} • {2} ms)", currentTestSummary.DpiPassed, currentTestSummary.DpiTotal, currentTestSummary.DpiAvgMs);
                testDpiResultLabel.ForeColor = Color.FromArgb(52, 211, 153);
            }
            else if (currentTestSummary.DpiPassed > 0)
            {
                testDpiResultLabel.Text = string.Format("⚠ Kısmi ({0}/{1})", currentTestSummary.DpiPassed, currentTestSummary.DpiTotal);
                testDpiResultLabel.ForeColor = Color.FromArgb(251, 191, 36);
            }
            else
            {
                testDpiResultLabel.Text = string.Format("✕ Erişim Yok (0/{0})", currentTestSummary.DpiTotal);
                testDpiResultLabel.ForeColor = Color.FromArgb(248, 113, 113);
            }

            if (currentTestSummary.GovPassed == currentTestSummary.GovTotal)
            {
                testGovResultLabel.Text = string.Format("✓ Sorunsuz ({0}/{1} • {2} ms)", currentTestSummary.GovPassed, currentTestSummary.GovTotal, currentTestSummary.GovAvgMs);
                testGovResultLabel.ForeColor = Color.FromArgb(52, 211, 153);
            }
            else if (currentTestSummary.GovPassed > 0)
            {
                testGovResultLabel.Text = string.Format("⚠ Kısmi ({0}/{1})", currentTestSummary.GovPassed, currentTestSummary.GovTotal);
                testGovResultLabel.ForeColor = Color.FromArgb(251, 191, 36);
            }
            else
            {
                testGovResultLabel.Text = string.Format("✕ Hata (0/{0})", currentTestSummary.GovTotal);
                testGovResultLabel.ForeColor = Color.FromArgb(248, 113, 113);
            }

            List<string> allFailed = new List<string>();
            for (int i = 0; i < currentTestSummary.FailedDpiNames.Count; i++)
            {
                allFailed.Add(currentTestSummary.FailedDpiNames[i]);
            }
            for (int i = 0; i < currentTestSummary.FailedGovNames.Count; i++)
            {
                allFailed.Add(currentTestSummary.FailedGovNames[i]);
            }

            if (allFailed.Count > 0)
            {
                testFailedDetailsLabel.Text = "Kalan: " + string.Join(", ", allFailed.ToArray());
                testFailedDetailsLabel.Visible = true;
            }
            else
            {
                testFailedDetailsLabel.Visible = false;
            }

            // Determine smart contextual recommendation across ALL profiles
            smartTargetActionId = string.Empty;
            string currentProfId = currentEffectiveProfile != null ? currentEffectiveProfile.Id : "kablonet";

            if (currentTestSummary.DpiPassed == 0 && currentTestSummary.GovPassed == 0)
            {
                smartSuggestionPanel.Visible = true;
                smartSuggestionLabel.Text = "İnternet bağlantısı yok gibi görünüyor. Wi-Fi veya modem bağlantınızı kontrol edin.";
                smartSuggestionButton.Visible = false;
            }
            else if (isPausedState && currentTestSummary.DpiPassed < currentTestSummary.DpiTotal)
            {
                smartSuggestionPanel.Visible = true;
                smartSuggestionLabel.Text = "Koruma kapalı olduğu için engelli servislere erişilemiyor.";
                smartSuggestionButton.Text = "Korumayı Aç & Dene";
                smartSuggestionButton.Visible = true;
                smartTargetActionId = "__enable__";
            }
            else if (!isPausedState && currentTestSummary.DpiPassed < currentTestSummary.DpiTotal)
            {
                smartSuggestionPanel.Visible = true;
                smartSuggestionButton.Visible = true;

                if (string.Equals(currentProfId, "kablonet", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Ev İnterneti modunda bazı servisler açılmadı. Türk Telekom / alternatif DNS modunu deneyin.";
                    smartSuggestionButton.Text = "Türk Telekom Modunu Dene";
                    smartTargetActionId = "turktelekom";
                }
                else if (string.Equals(currentProfId, "turktelekom", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Türk Telekom (-6) modunda görsel veya site eksik kaldıysa sıralı SNI + tam liste modunu deneyin.";
                    smartSuggestionButton.Text = "TT (SNI + Görsel) Dene";
                    smartTargetActionId = "turktelekom_sni";
                }
                else if (string.Equals(currentProfId, "turktelekom_sni", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Sıralı SNI yetmediyse 1-byte bölme + güçlü sahte paket + Yandex DNS modunu deneyin.";
                    smartSuggestionButton.Text = "TT (Fake + Yandex) Dene";
                    smartTargetActionId = "turktelekom_fake";
                }
                else if (string.Equals(currentProfId, "turktelekom_fake", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Fake + Yandex yeterli olmadıysa düşük TTL (-3) yedeğini deneyin.";
                    smartSuggestionButton.Text = "TT Düşük TTL (-3) Dene";
                    smartTargetActionId = "turktelekom_ttl3";
                }
                else if (string.Equals(currentProfId, "turktelekom_ttl3", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Düşük TTL (-3) yeterli olmadıysa Superonline (-6 + düşük TTL) modunu deneyin.";
                    smartSuggestionButton.Text = "Superonline Modunu Dene";
                    smartTargetActionId = "superonline";
                }
                else if (string.Equals(currentProfId, "superonline", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Düşük TTL yeterli olmadıysa DNS'siz -6 alternatif modunu deneyin.";
                    smartSuggestionButton.Text = "Superonline (-6) Dene";
                    smartTargetActionId = "superonline_alt";
                }
                else if (string.Equals(currentProfId, "superonline_alt", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Mobil Hotspot / OpenDNS (:5353) modunu deneyebilirsiniz.";
                    smartSuggestionButton.Text = "Hotspot Modunu Dene";
                    smartTargetActionId = "hotspot";
                }
                else if (string.Equals(currentProfId, "hotspot", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Akıllı liste dışında kalan alan adları için Tam Trafik (-5) modunu deneyin.";
                    smartSuggestionButton.Text = "Tam Trafik (-5) Dene";
                    smartTargetActionId = "superonline_agresif";
                }
                else if (string.Equals(currentProfId, "superonline_agresif", StringComparison.OrdinalIgnoreCase))
                {
                    smartSuggestionLabel.Text = "Farklı bir paket stratejisi için Tam Trafik Evrensel (-9) modunu deneyin.";
                    smartSuggestionButton.Text = "Evrensel (-9) Dene";
                    smartTargetActionId = "any_country";
                }
                else
                {
                    smartSuggestionLabel.Text = "Diğer modlarda sorun yaşandı. Varsayılan Ev İnterneti moduna dönüp test edin.";
                    smartSuggestionButton.Text = "Ev İnternetine Dön";
                    smartTargetActionId = "kablonet";
                }
            }
            else if (!isPausedState && !string.Equals(currentProfId, "kablonet", StringComparison.OrdinalIgnoreCase) && currentTestSummary.GovPassed < currentTestSummary.GovTotal)
            {
                smartSuggestionPanel.Visible = true;
                smartSuggestionLabel.Text = "Resmi (.gov.tr) siteler bu modda açılmıyorsa Ev İnterneti moduna dönün.";
                smartSuggestionButton.Text = "Ev İnternetine Dön";
                smartSuggestionButton.Visible = true;
                smartTargetActionId = "kablonet";
            }
            else
            {
                smartSuggestionPanel.Visible = false;
            }

            smartSuggestionPanel.Invalidate();
        }

        private void OnSmartSuggestionClick(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(smartTargetActionId)) return;

            if (string.Equals(smartTargetActionId, "__enable__", StringComparison.OrdinalIgnoreCase))
            {
                DpiProfile target = appContext.GetEffectiveNetworkProfile();
                appContext.SwitchProfileAndTest(target.Id);
            }
            else
            {
                appContext.SwitchProfileAndTest(smartTargetActionId);
            }
        }

        private void RecalculateLayout()
        {
            RecalculateLayout(false);
        }

        private void RecalculateLayout(bool reserveScrollbar)
        {
            int formW = S(440);
            int headerH = S(50);
            int padX = S(16);
            int scrollPad = reserveScrollbar ? SystemInformation.VerticalScrollBarWidth : 0;
            int cardW = formW - padX * 2 - scrollPad;

            headerPanel.Bounds = new Rectangle(0, 0, formW, headerH);
            headerTitleLabel.Location = new Point(padX, S(7));
            headerSubLabel.Location = new Point(padX, S(27));

            int btnH = S(28);
            int exitW = S(88);
            int hideW = S(98);
            int btnY = (headerH - btnH) / 2;
            exitAppButton.Bounds = new Rectangle(formW - padX - exitW, btnY, exitW, btnH);
            hideToTrayButton.Bounds = new Rectangle(exitAppButton.Left - S(8) - hideW, btnY, hideW, btnH);

            int y = S(10);

            // Conditional Update Banner
            if (updateBannerPanel.Visible)
            {
                int bannerH = updateApplyButton.Visible ? S(74) : S(52);
                updateBannerPanel.Bounds = new Rectangle(padX, y, cardW, bannerH);

                int dismissSz = S(22);
                updateDismissButton.Bounds = new Rectangle(cardW - S(10) - dismissSz, S(8), dismissSz, dismissSz);

                int titleW = updateDismissButton.Visible ? (cardW - S(48)) : (cardW - S(24));
                updateBannerTitleLabel.Bounds = new Rectangle(S(12), S(7), titleW, S(18));
                updateBannerDescLabel.Bounds = new Rectangle(S(12), S(26), cardW - S(24), S(18));

                if (updateApplyButton.Visible)
                {
                    updateApplyButton.Bounds = new Rectangle(S(12), S(45), S(124), S(22));
                }

                y += bannerH + S(8);
            }

            // Hero Card
            int heroH = S(130);
            heroCardPanel.Bounds = new Rectangle(padX, y, cardW, heroH);
            int powerSz = S(56);
            heroPowerButton.Bounds = new Rectangle((cardW - powerSz) / 2, S(10), powerSz, powerSz);
            heroStatusLabel.Bounds = new Rectangle(S(12), S(70), cardW - S(24), S(22));
            heroProfileLabel.Bounds = new Rectangle(S(12), S(92), cardW - S(24), S(18));
            heroHintLabel.Bounds = new Rectangle(S(12), S(109), cardW - S(24), S(16));
            y += heroH + S(10);

            // Profiles Section
            profileSectionLabel.Location = new Point(padX + S(2), y);
            y += S(16);

            for (int i = 0; i < primaryCards.Count; i++)
            {
                ProfileOptionCard card = primaryCards[i];
                card.Bounds = new Rectangle(padX, y, cardW, S(48));
                y += S(48) + S(6);
            }

            advancedProfilesToggle.Bounds = new Rectangle(padX, y, cardW, S(32));
            y += S(32) + S(6);

            for (int i = 0; i < advancedCards.Count; i++)
            {
                ProfileOptionCard card = advancedCards[i];
                card.Visible = isAdvancedExpanded;
                if (isAdvancedExpanded)
                {
                    card.Bounds = new Rectangle(padX, y, cardW, S(48));
                    y += S(48) + S(6);
                }
            }

            y += S(4);

            // Connection Test Card
            int testTopPad = S(10);
            testTitleLabel.Location = new Point(S(14), testTopPad + S(2));
            runTestButton.Bounds = new Rectangle(cardW - S(116) - S(14), testTopPad - S(1), S(116), S(25));

            int testInnerY = testTopPad + S(30);
            if (currentTestSummary == null)
            {
                testIdleHintLabel.Bounds = new Rectangle(S(14), testInnerY, cardW - S(28), S(24));
                testInnerY += S(28);
            }
            else
            {
                testDpiRowLabel.Bounds = new Rectangle(S(14), testInnerY, S(172), S(20));
                testDpiResultLabel.Bounds = new Rectangle(S(186), testInnerY, cardW - S(200), S(20));
                testInnerY += S(22);

                testGovRowLabel.Bounds = new Rectangle(S(14), testInnerY, S(172), S(20));
                testGovResultLabel.Bounds = new Rectangle(S(186), testInnerY, cardW - S(200), S(20));
                testInnerY += S(22);

                if (testFailedDetailsLabel.Visible)
                {
                    testFailedDetailsLabel.Bounds = new Rectangle(S(14), testInnerY, cardW - S(28), S(18));
                    testInnerY += S(20);
                }
                else
                {
                    testInnerY += S(2);
                }

                if (smartSuggestionPanel.Visible)
                {
                    int sugH = smartSuggestionButton.Visible ? S(72) : S(46);
                    smartSuggestionPanel.Bounds = new Rectangle(S(12), testInnerY, cardW - S(24), sugH);
                    smartSuggestionLabel.Bounds = new Rectangle(S(10), S(7), smartSuggestionPanel.Width - S(20), S(32));
                    if (smartSuggestionButton.Visible)
                    {
                        smartSuggestionButton.Bounds = new Rectangle(S(10), S(41), S(196), S(23));
                    }
                    testInnerY += sugH + S(8);
                }
                else
                {
                    testInnerY += S(4);
                }
            }

            int testCardH = testInnerY + S(6);
            testCardPanel.Bounds = new Rectangle(padX, y, cardW, testCardH);
            y += testCardH + S(8);

            // Auto-start Card
            int autoH = S(44);
            autoStartCardPanel.Bounds = new Rectangle(padX, y, cardW, autoH);
            autoStartTitleLabel.Bounds = new Rectangle(S(14), S(5), cardW - S(76), S(18));
            autoStartDescLabel.Bounds = new Rectangle(S(14), S(23), cardW - S(76), S(15));
            autoStartToggle.Bounds = new Rectangle(cardW - S(52), (autoH - S(22)) / 2, S(40), S(22));
            y += autoH + S(8);

            // Tech Drawer Header + Update Check + Restart Button
            int restartW = S(68);
            int updateW = S(84);
            int gap = S(6);
            int toggleW = cardW - restartW - updateW - gap * 2;
            techDrawerToggle.Bounds = new Rectangle(padX, y, toggleW, S(32));
            checkUpdateButton.Bounds = new Rectangle(techDrawerToggle.Right + gap, y, updateW, S(32));
            restartButton.Bounds = new Rectangle(checkUpdateButton.Right + gap, y, restartW, S(32));
            y += S(32) + S(8);

            // Tech Drawer Content
            techDrawerPanel.Visible = isTechExpanded;
            if (isTechExpanded)
            {
                int drawerH = S(174);
                techDrawerPanel.Bounds = new Rectangle(padX, y, cardW, drawerH);
                cmdInfoLabel.Bounds = new Rectangle(S(10), S(10), cardW - S(94), S(22));
                copyCmdButton.Bounds = new Rectangle(cardW - S(78), S(8), S(68), S(24));
                logTextBox.Bounds = new Rectangle(S(10), S(38), cardW - S(20), S(100));
                int drawerBtnY = S(143);
                int drawerBtnH = S(24);
                int diagW = S(132);
                int cacheW = S(122);
                int clearW = S(94);
                sendDiagButton.Bounds = new Rectangle(S(10), drawerBtnY, diagW, drawerBtnH);
                clearCacheButton.Bounds = new Rectangle(sendDiagButton.Right + S(6), drawerBtnY, cacheW, drawerBtnH);
                clearLogButton.Bounds = new Rectangle(cardW - S(10) - clearW, drawerBtnY, clearW, drawerBtnH);
                y += drawerH + S(10);
            }
            else
            {
                y += S(4);
            }

            // Clamp height to current screen working area and grow upward if near bottom
            Screen activeScreen = Screen.FromPoint(Visible ? new Point(Left + Width / 2, Top + Height / 2) : Cursor.Position);
            Rectangle wa = activeScreen.WorkingArea;
            int maxFormH = Math.Max(S(380), wa.Height - S(24));
            int desiredFormH = headerH + y;
            int finalFormH = Math.Min(desiredFormH, maxFormH);
            bool needsScroll = desiredFormH > maxFormH;

            if (needsScroll && !reserveScrollbar)
            {
                RecalculateLayout(true);
                return;
            }

            int oldBottom = Bottom;
            bool wasVisible = Visible;

            ClientSize = new Size(formW, finalFormH);
            bodyScrollPanel.Bounds = new Rectangle(0, headerH, formW, finalFormH - headerH);
            bodyScrollPanel.AutoScroll = needsScroll;
            if (needsScroll)
            {
                bodyScrollPanel.AutoScrollMinSize = new Size(0, y);
            }
            else
            {
                bodyScrollPanel.AutoScrollMinSize = Size.Empty;
            }

            if (wasVisible && !hasCustomPosition)
            {
                PositionBottomRightNearTray();
            }
            else if (wasVisible && hasCustomPosition)
            {
                // Keep bottom anchored when growing if it would overflow working area bottom
                int newTop = Top;
                if (Top + finalFormH > wa.Bottom - S(8))
                {
                    newTop = Math.Max(wa.Top + S(8), oldBottom - finalFormH);
                }
                if (newTop != Top)
                {
                    Top = newTop;
                }
            }
        }

        private void OnPaintHeroCard(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = new Rectangle(0, 0, heroCardPanel.Width - 1, heroCardPanel.Height - 1);
            if (rect.Width <= 4 || rect.Height <= 4) return;

            Color topColor;
            Color botColor;
            Color borderColor;

            if (isTestingState)
            {
                topColor = Color.FromArgb(20, 34, 62);
                botColor = Color.FromArgb(20, 26, 42);
                borderColor = Color.FromArgb(59, 130, 246);
            }
            else if (isProtectionActiveState)
            {
                topColor = Color.FromArgb(14, 43, 36);
                botColor = Color.FromArgb(20, 27, 40);
                borderColor = Color.FromArgb(16, 185, 129);
            }
            else if (!isPausedState)
            {
                topColor = Color.FromArgb(52, 22, 26);
                botColor = Color.FromArgb(24, 24, 36);
                borderColor = Color.FromArgb(239, 68, 68);
            }
            else
            {
                topColor = Color.FromArgb(36, 30, 22);
                botColor = Color.FromArgb(22, 26, 38);
                borderColor = Color.FromArgb(120, 88, 36);
            }

            using (GraphicsPath path = UiHelpers.CreateRoundedRect(rect, S(14)))
            {
                using (LinearGradientBrush lg = new LinearGradientBrush(rect, topColor, botColor, LinearGradientMode.Vertical))
                {
                    g.FillPath(lg, path);
                }
                using (Pen pen = new Pen(borderColor, 1.2f))
                {
                    g.DrawPath(pen, path);
                }
            }
        }

        private void ScrollLogToEnd()
        {
            if (logTextBox.Visible && logTextBox.TextLength > 0)
            {
                logTextBox.SelectionStart = logTextBox.TextLength;
                logTextBox.ScrollToCaret();
            }
        }

        public void AppendLogLine(string line)
        {
            logLines.Add(line);
            if (logLines.Count > MaxLogLines)
            {
                logLines.RemoveAt(0);
            }
            logTextBox.Lines = logLines.ToArray();
            ScrollLogToEnd();
        }

        public void SetDiagnosticButtonStatus(string text, bool enabled)
        {
            if (sendDiagButton == null) return;
            sendDiagButton.Enabled = enabled;
            sendDiagButton.Text = text;
            sendDiagButton.Invalidate();
            if (enabled && !string.Equals(text, "Tanı Raporu Gönder", StringComparison.Ordinal))
            {
                ScheduleButtonReset(sendDiagButton, "Tanı Raporu Gönder");
            }
        }

        public void SetCacheClearedFeedback(string text)
        {
            if (clearCacheButton == null) return;
            clearCacheButton.Text = text;
            clearCacheButton.Invalidate();
            ScheduleButtonReset(clearCacheButton, "Önbellek & DNS");
        }

        private void ScheduleButtonReset(PillButton button, string originalText)
        {
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 3200;
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                if (!IsDisposed && !button.IsDisposed)
                {
                    button.Text = originalText;
                    button.Invalidate();
                }
            };
            t.Start();
        }
    }
}
