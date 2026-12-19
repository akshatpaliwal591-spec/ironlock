// IronLock for Windows - shared model, rules, crypto and pipe protocol.
// Written for C# 5 / .NET Framework 4.8 so it builds with the csc.exe that ships with Windows.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace IronLock
{
    public static class LockModes
    {
        public const string None = "NONE";
        public const string Forever = "FOREVER";
        public const string RandomPassword = "RANDOM_PASSWORD";
    }

    public class AppRule
    {
        public string Exe { get; set; }   // lower-case file name, e.g. "steam.exe"
        public string Name { get; set; }  // friendly name for the UI
        public int Start { get; set; }    // minutes after midnight, -1 = always blocked
        public int End { get; set; }

        public AppRule() { Start = -1; End = -1; }

        public bool IsScheduled()
        {
            return Start >= 0 && Start <= 1439 && End >= 0 && End <= 1439 && Start != End;
        }

        public bool IsActiveAt(DateTime t)
        {
            if (!IsScheduled()) return true;
            int now = t.Hour * 60 + t.Minute;
            if (Start < End) return now >= Start && now < End;   // same-day window, 06:00-09:00
            return now >= Start || now < End;                    // overnight window, 22:00-06:00
        }

        public string FormatWindow()
        {
            if (!IsScheduled()) return "Always (24/7)";
            return Rules.FormatMinutes(Start) + " – " + Rules.FormatMinutes(End);
        }
    }

    public class Config
    {
        public List<string> Domains { get; set; }
        public List<AppRule> Apps { get; set; }
        public string LockMode { get; set; }
        public string PwdHash { get; set; }
        public string PwdSalt { get; set; }

        public Config()
        {
            Domains = new List<string>();
            Apps = new List<AppRule>();
            LockMode = LockModes.None;
        }

        public bool IsLocked() { return LockMode != LockModes.None; }
    }

    public class BlockEvent
    {
        public long Id { get; set; }
        public string Exe { get; set; }
        public string Name { get; set; }
        public string Until { get; set; }
        public string Time { get; set; }
    }

    public class AppRuleView
    {
        public string Exe { get; set; }
        public string Name { get; set; }
        public string Window { get; set; }
        public bool Scheduled { get; set; }
        public bool ActiveNow { get; set; }
    }

    public class StatusDto
    {
        public string Version { get; set; }
        public string LockMode { get; set; }
        public List<string> Domains { get; set; }
        public List<AppRuleView> Apps { get; set; }
        public bool HostsOk { get; set; }
        public bool DohPolicyOk { get; set; }
        public string HostsError { get; set; }
        public List<BlockEvent> Events { get; set; }
    }

    public class Request
    {
        public string Cmd { get; set; }
        public string Value { get; set; }
        public string Exe { get; set; }
        public string Name { get; set; }
        public int Start { get; set; }
        public int End { get; set; }
        public long Since { get; set; }
    }

    public class Response
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public string Message { get; set; }
        public StatusDto Status { get; set; }
    }

    public static class Rules
    {
        public const string Version = "1.0";

        // Processes that must never be blocked: killing them would break Windows or IronLock itself.
        static readonly HashSet<string> ProtectedExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "system", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe", "lsass.exe",
            "svchost.exe", "explorer.exe", "dwm.exe", "fontdrvhost.exe", "sihost.exe", "ctfmon.exe",
            "runtimebroker.exe", "searchhost.exe", "startmenuexperiencehost.exe", "shellexperiencehost.exe",
            "textinputhost.exe", "logonui.exe", "userinit.exe", "conhost.exe", "taskhostw.exe",
            "securityhealthsystray.exe", "securityhealthservice.exe", "msmpeng.exe", "audiodg.exe",
            "lockapp.exe", "ironlock.exe", "ironlockservice.exe"
        };

        public static string NormalizeDomain(string input)
        {
            if (input == null) return "";
            string d = input.Trim().ToLowerInvariant();
            if (d.StartsWith("https://")) d = d.Substring(8);
            else if (d.StartsWith("http://")) d = d.Substring(7);
            d = CutAt(d, '/'); d = CutAt(d, '?'); d = CutAt(d, '#');
            int at = d.LastIndexOf('@');
            if (at >= 0) d = d.Substring(at + 1);           // strip "user:pass@"
            d = CutAt(d, ':');                              // strip port
            d = d.TrimEnd('.');
            if (d.StartsWith("www.")) d = d.Substring(4);
            if (d.StartsWith("m.")) d = d.Substring(2);
            return d;
        }

        static string CutAt(string s, char c)
        {
            int i = s.IndexOf(c);
            return i >= 0 ? s.Substring(0, i) : s;
        }

        public static bool IsValidDomain(string d)
        {
            if (string.IsNullOrEmpty(d) || d.Length > 253 || !d.Contains(".")) return false;
            if (d.StartsWith(".") || d.EndsWith(".") || d.Contains("..")) return false;
            foreach (char c in d)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.';
                if (!ok) return false;
            }
            return true;
        }

        public static string NormalizeExe(string input)
        {
            if (input == null) return "";
            string e = Path.GetFileName(input.Trim().Trim('"')).ToLowerInvariant();
            if (e.Length > 0 && !e.EndsWith(".exe")) e += ".exe";
            return e;
        }

        public static bool IsProtectedExe(string exe)
        {
            return ProtectedExes.Contains(exe) || ProtectedExes.Contains(Path.GetFileNameWithoutExtension(exe));
        }

        public static string FormatMinutes(int total)
        {
            int h24 = (total / 60) % 24, m = total % 60;
            string ampm = h24 < 12 ? "AM" : "PM";
            int h12 = h24 == 0 ? 12 : (h24 > 12 ? h24 - 12 : h24);
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00} {2}", h12, m, ampm);
        }

        /// While locked, an existing app rule may only be made stricter (switched to 24/7), never weakened.
        public static bool LockedChangeAllowed(AppRule existing, AppRule proposed)
        {
            if (existing == null) return true;
            return !proposed.IsScheduled() && existing.IsScheduled();
        }

        // ---------------------------------------------------------------- hosts file
        public const string HostsBegin = "# >>> IronLock BEGIN - managed by IronLock, do not edit";
        public const string HostsEnd = "# <<< IronLock END";
        static readonly string[] Prefixes = { "", "www.", "m.", "mobile.", "web.", "app." };

        /// Returns [original] with the IronLock section replaced by entries for [domains] (or removed if empty).
        public static string ApplyHostsBlock(string original, IList<string> domains)
        {
            string text = StripHostsBlock(original ?? "").TrimEnd('\r', '\n');
            if (domains == null || domains.Count == 0) return text + "\r\n";
            var sb = new StringBuilder(text);
            sb.Append("\r\n\r\n").Append(HostsBegin).Append("\r\n");
            foreach (string d in domains.OrderBy(x => x, StringComparer.Ordinal))
            {
                foreach (string p in Prefixes)
                {
                    sb.Append("0.0.0.0 ").Append(p).Append(d).Append("\r\n");
                    sb.Append(":: ").Append(p).Append(d).Append("\r\n");
                }
            }
            sb.Append(HostsEnd).Append("\r\n");
            return sb.ToString();
        }

        public static string StripHostsBlock(string text)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var kept = new List<string>();
            bool inside = false;
            foreach (string line in lines)
            {
                if (line.StartsWith("# >>> IronLock BEGIN")) { inside = true; continue; }
                if (line.StartsWith(HostsEnd)) { inside = false; continue; }
                if (!inside) kept.Add(line);
            }
            return string.Join("\r\n", kept);
        }
    }

    public static class VaultCrypto
    {
        const string Alphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        const int Iterations = 100000;

        /// Generates a 32-char key that is hashed and immediately discarded: nobody ever sees it.
        public static void CreateUnreachableKey(out string hashB64, out string saltB64)
        {
            var rng = new RNGCryptoServiceProvider();
            char[] key = new char[32];
            byte[] b = new byte[1];
            for (int i = 0; i < key.Length; )
            {
                rng.GetBytes(b);
                if (b[0] >= 248) continue;          // 248 = 62*4, avoids modulo bias
                key[i++] = Alphanumeric[b[0] % 62];
            }
            byte[] salt = new byte[16];
            rng.GetBytes(salt);
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            Array.Clear(key, 0, key.Length);
            try
            {
                hashB64 = Convert.ToBase64String(Pbkdf2(keyBytes, salt));
                saltB64 = Convert.ToBase64String(salt);
            }
            finally { Array.Clear(keyBytes, 0, keyBytes.Length); }
        }

        public static bool Verify(string attempt, string hashB64, string saltB64)
        {
            if (attempt == null || hashB64 == null || saltB64 == null) return false;
            byte[] expected = Convert.FromBase64String(hashB64);
            byte[] pwd = Encoding.UTF8.GetBytes(attempt);
            try { return FixedTimeEquals(expected, Pbkdf2(pwd, Convert.FromBase64String(saltB64))); }
            finally { Array.Clear(pwd, 0, pwd.Length); }
        }

        public static byte[] Pbkdf2(byte[] pwd, byte[] salt)
        {
            using (var kdf = new Rfc2898DeriveBytes(pwd, salt, Iterations, HashAlgorithmName.SHA256))
                return kdf.GetBytes(32);
        }

        static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    public static class Pipe
    {
        public const string Name = "IronLockPipe";

        public static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        }

        /// Sends one request to the IronLock service. Returns null if the service can't be reached.
        public static Response Send(Request req, int timeoutMs)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", Name, PipeDirection.InOut))
                {
                    client.Connect(timeoutMs);
                    var enc = new UTF8Encoding(false);
                    var writer = new StreamWriter(client, enc) { AutoFlush = true };
                    var reader = new StreamReader(client, enc);
                    writer.WriteLine(Json().Serialize(req));
                    string line = reader.ReadLine();
                    if (line == null) return null;
                    return Json().Deserialize<Response>(line);
                }
            }
            catch (Exception) { return null; }
        }
    }
}
