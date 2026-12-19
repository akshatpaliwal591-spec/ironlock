// IronLock for Windows - the enforcement service (runs as LocalSystem).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace IronLock
{
    public class IronLockService : ServiceBase
    {
        public const string SvcName = "IronLockSvc";
        Engine engine;

        public IronLockService()
        {
            ServiceName = SvcName;
            CanStop = true;
            AutoLog = true;
        }

        protected override void OnStart(string[] args)
        {
            engine = new Engine();
            engine.Start();
        }

        protected override void OnStop()
        {
            if (engine != null) engine.Stop();
        }

        public static int Main(string[] args)
        {
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (cmd == "--selftest") return SelfTest.Run();
            if (cmd == "--cleanup") return Engine.Cleanup();
            if (cmd == "--console")
            {
                var e = new Engine();
                e.Start();
                Console.WriteLine("IronLock engine running in console mode. Press Enter to stop.");
                if (Console.ReadLine() == null) Thread.Sleep(Timeout.Infinite);   // no console input: run until killed
                e.Stop();
                return 0;
            }
            ServiceBase.Run(new IronLockService());
            return 0;
        }
    }

    public class Engine
    {
        // IRONLOCK_TEST_DIR (console mode only) sandboxes the engine: config and a fake hosts file live in
        // that folder, and browser policies / service and folder permissions are left untouched.
        static readonly string TestDir = Environment.GetEnvironmentVariable("IRONLOCK_TEST_DIR");
        static readonly bool Sandbox = !string.IsNullOrEmpty(TestDir) && Environment.UserInteractive;
        static readonly string DataDir = Sandbox ? TestDir : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "IronLock");
        static readonly string ConfigPath = Path.Combine(DataDir, "config.json");
        static readonly string HostsPath = Sandbox ? Path.Combine(TestDir, "hosts")
            : Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");

        // Service ACLs. Unlocked = Windows default. Locked = Administrators may query/start but not
        // stop, pause, reconfigure, delete or re-permission the service; only SYSTEM keeps full control.
        const string SddlUnlocked =
            "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";
        const string SddlLocked =
            "D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCLCSWRPLOCRRC;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";

        readonly object sync = new object();
        Config config;
        volatile bool running;
        volatile bool dirty = true;
        bool? appliedLockState;
        bool hostsOk, dohOk;
        string hostsError;
        long nextEventId = 1;
        readonly List<BlockEvent> events = new List<BlockEvent>();
        readonly Dictionary<string, DateTime> lastEventFor = new Dictionary<string, DateTime>();

        public void Start()
        {
            Directory.CreateDirectory(DataDir);
            config = LoadConfig();
            running = true;
            new Thread(EnforceLoop) { IsBackground = true, Name = "IronLockEnforce" }.Start();
            new Thread(PipeLoop) { IsBackground = true, Name = "IronLockPipe" }.Start();
        }

        public void Stop() { running = false; }

        // ------------------------------------------------------------ config I/O

        static Config LoadConfig()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var c = Pipe.Json().Deserialize<Config>(File.ReadAllText(ConfigPath, Encoding.UTF8));
                    if (c != null)
                    {
                        if (c.Domains == null) c.Domains = new List<string>();
                        if (c.Apps == null) c.Apps = new List<AppRule>();
                        if (c.LockMode == null) c.LockMode = LockModes.None;
                        return c;
                    }
                }
            }
            catch (Exception ex) { Log("Could not read config: " + ex.Message); }
            return new Config();
        }

        void SaveConfig()
        {
            // Write to a temp file then swap, so a crash mid-write never leaves a half-written vault.
            string tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, Pipe.Json().Serialize(config), new UTF8Encoding(false));
            if (File.Exists(ConfigPath)) File.Replace(tmp, ConfigPath, null);
            else File.Move(tmp, ConfigPath);
            dirty = true;
        }

        // ------------------------------------------------------------ enforcement

        void EnforceLoop()
        {
            int tick = 0;
            while (running)
            {
                try { KillBlockedApps(); } catch (Exception ex) { Log("App enforcement: " + ex.Message); }
                // Re-assert the hosts file, browser policies and ACLs every 10 s, or at once after a change.
                if (dirty || tick % 10 == 0)
                {
                    dirty = false;
                    try { EnforceHosts(); } catch (Exception ex) { hostsOk = false; hostsError = ex.Message; }
                    if (Sandbox) dohOk = true;
                    else
                    {
                        try { EnforceBrowserPolicies(); } catch (Exception ex) { dohOk = false; Log("Policies: " + ex.Message); }
                        try { EnforceLockProtection(); } catch (Exception ex) { Log("Protection: " + ex.Message); }
                    }
                }
                tick++;
                Thread.Sleep(1000);
            }
        }

        void KillBlockedApps()
        {
            List<AppRule> rules;
            lock (sync) rules = config.Apps.ToList();
            DateTime now = DateTime.Now;
            foreach (var rule in rules)
            {
                if (!rule.IsActiveAt(now) || Rules.IsProtectedExe(rule.Exe)) continue;
                Process[] procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(rule.Exe));
                bool killed = false;
                foreach (var p in procs)
                {
                    try { p.Kill(); killed = true; } catch (Exception) { }
                    p.Dispose();
                }
                if (killed) RecordBlock(rule, now);
            }
        }

        void RecordBlock(AppRule rule, DateTime now)
        {
            lock (sync)
            {
                DateTime last;
                if (lastEventFor.TryGetValue(rule.Exe, out last) && (now - last).TotalSeconds < 15) return;
                lastEventFor[rule.Exe] = now;
                events.Add(new BlockEvent
                {
                    Id = nextEventId++,
                    Exe = rule.Exe,
                    Name = rule.Name ?? rule.Exe,
                    Until = rule.IsScheduled() ? Rules.FormatMinutes(rule.End) : "",
                    Time = now.ToString("HH:mm:ss")
                });
                if (events.Count > 50) events.RemoveAt(0);
            }
        }

        void EnforceHosts()
        {
            List<string> domains;
            lock (sync) domains = config.Domains.ToList();
            string current = File.Exists(HostsPath) ? File.ReadAllText(HostsPath) : "";
            string wanted = Rules.ApplyHostsBlock(current, domains);
            if (wanted != current)
            {
                var info = new FileInfo(HostsPath);
                if (info.Exists && info.IsReadOnly) info.IsReadOnly = false;
                File.WriteAllText(HostsPath, wanted, new UTF8Encoding(false));
                FlushDns();
            }
            hostsOk = true;
            hostsError = null;
        }

        // Browsers with built-in "secure DNS" (DNS-over-HTTPS) can skip the hosts file, so it is
        // switched off by policy while any website is blocked.
        static readonly string[] ChromiumPolicyKeys =
        {
            @"SOFTWARE\Policies\Google\Chrome",
            @"SOFTWARE\Policies\Microsoft\Edge",
            @"SOFTWARE\Policies\BraveSoftware\Brave",
            @"SOFTWARE\Policies\Opera Software\Opera",
            @"SOFTWARE\Policies\Vivaldi"
        };
        const string FirefoxDohKey = @"SOFTWARE\Policies\Mozilla\Firefox\DNSOverHTTPS";

        void EnforceBrowserPolicies()
        {
            bool want;
            lock (sync) want = config.Domains.Count > 0;
            if (want)
            {
                foreach (string k in ChromiumPolicyKeys)
                    using (var key = Registry.LocalMachine.CreateSubKey(k))
                        if (!"off".Equals(key.GetValue("DnsOverHttpsMode") as string))
                            key.SetValue("DnsOverHttpsMode", "off", RegistryValueKind.String);
                using (var key = Registry.LocalMachine.CreateSubKey(FirefoxDohKey))
                {
                    key.SetValue("Enabled", 0, RegistryValueKind.DWord);
                    key.SetValue("Locked", 1, RegistryValueKind.DWord);
                }
            }
            else
            {
                RemoveBrowserPolicies();
            }
            dohOk = true;
        }

        static void RemoveBrowserPolicies()
        {
            foreach (string k in ChromiumPolicyKeys)
                using (var key = Registry.LocalMachine.OpenSubKey(k, true))
                    if (key != null) key.DeleteValue("DnsOverHttpsMode", false);
            Registry.LocalMachine.DeleteSubKeyTree(FirefoxDohKey, false);
        }

        void EnforceLockProtection()
        {
            bool locked;
            lock (sync) locked = config.IsLocked();
            if (appliedLockState == locked) return;

            // 1. Service permissions: Administrators can't stop or delete the service while locked.
            RunQuiet("sc.exe", "sdset " + IronLockService.SvcName + " " + (locked ? SddlLocked : SddlUnlocked));

            // 2. Folder permissions: Administrators can only read IronLock's data and program files while locked.
            SetFolderAcl(DataDir, locked);
            string exeDir = Path.GetDirectoryName(typeof(Engine).Assembly.Location);
            if (exeDir != null && exeDir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    StringComparison.OrdinalIgnoreCase))
                SetFolderAcl(exeDir, locked);

            // 3. The service's registry key: Administrators can't remove the service from the registry while locked.
            SetServiceKeyAcl(locked);

            appliedLockState = locked;
        }

        static void SetFolderAcl(string dir, bool locked)
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                locked ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl, inherit, PropagationFlags.None,
                AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            Directory.SetAccessControl(dir, sec);
        }

        static void SetServiceKeyAcl(bool locked)
        {
            string path = @"SYSTEM\CurrentControlSet\Services\" + IronLockService.SvcName;
            using (var key = Registry.LocalMachine.OpenSubKey(path,
                RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadKey))
            {
                if (key == null) return;
                var sec = new RegistrySecurity();
                sec.SetAccessRuleProtection(true, false);
                var inherit = InheritanceFlags.ContainerInherit;
                sec.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    RegistryRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    locked ? RegistryRights.ReadKey : RegistryRights.FullControl, inherit, PropagationFlags.None,
                    AccessControlType.Allow));
                sec.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                    RegistryRights.ReadKey, inherit, PropagationFlags.None, AccessControlType.Allow));
                key.SetAccessControl(sec);
            }
        }

        // ------------------------------------------------------------ pipe server

        void PipeLoop()
        {
            while (running)
            {
                NamedPipeServerStream server = null;
                try
                {
                    var sec = new PipeSecurity();
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                        PipeAccessRights.FullControl, AccessControlType.Allow));
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                        PipeAccessRights.ReadWrite, AccessControlType.Allow));
                    server = new NamedPipeServerStream(Pipe.Name, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.None, 8192, 8192, sec);
                    server.WaitForConnection();
                    var conn = server;
                    server = null;
                    ThreadPool.QueueUserWorkItem(delegate { Serve(conn); });
                }
                catch (Exception ex)
                {
                    Log("Pipe: " + ex.Message);
                    if (server != null) server.Dispose();
                    Thread.Sleep(500);
                }
            }
        }

        void Serve(NamedPipeServerStream conn)
        {
            using (conn)
            {
                try
                {
                    var enc = new UTF8Encoding(false);
                    var reader = new StreamReader(conn, enc);
                    var writer = new StreamWriter(conn, enc) { AutoFlush = true };
                    string line = reader.ReadLine();
                    if (line == null || line.Length > 64 * 1024) return;
                    Response resp;
                    try { resp = Handle(Pipe.Json().Deserialize<Request>(line)); }
                    catch (Exception ex) { resp = new Response { Ok = false, Error = ex.Message }; }
                    writer.WriteLine(Pipe.Json().Serialize(resp));
                    conn.WaitForPipeDrain();
                }
                catch (Exception) { }
            }
        }

        Response Handle(Request r)
        {
            if (r == null || r.Cmd == null) return Fail("Empty request");
            lock (sync)
            {
                switch (r.Cmd)
                {
                    case "status":
                        return Ok(null, r.Since);

                    case "addDomain":
                    {
                        string d = Rules.NormalizeDomain(r.Value);
                        if (!Rules.IsValidDomain(d)) return Fail("Enter a valid website like youtube.com");
                        if (!config.Domains.Contains(d)) { config.Domains.Add(d); SaveConfig(); }
                        return Ok(d + " is now blocked in every browser.", 0);
                    }

                    case "removeDomain":
                        if (config.IsLocked()) return Fail("The vault is locked. Blocked websites can't be removed.");
                        if (config.Domains.Remove(r.Value)) SaveConfig();
                        return Ok(null, 0);

                    case "addApp":
                    {
                        string exe = Rules.NormalizeExe(r.Exe);
                        if (exe.Length < 5) return Fail("Pick a program (.exe) to block.");
                        if (Rules.IsProtectedExe(exe)) return Fail(exe + " is part of Windows or IronLock and can't be blocked.");
                        var proposed = new AppRule { Exe = exe, Name = string.IsNullOrWhiteSpace(r.Name) ? exe : r.Name.Trim(), Start = r.Start, End = r.End };
                        if (!proposed.IsScheduled()) { proposed.Start = -1; proposed.End = -1; }
                        var existing = config.Apps.FirstOrDefault(a => a.Exe == exe);
                        if (config.IsLocked() && !Rules.LockedChangeAllowed(existing, proposed))
                            return Fail("The vault is locked: " + proposed.Name + "'s existing rule can only be made stricter (Always Blocked).");
                        if (existing != null) config.Apps.Remove(existing);
                        config.Apps.Add(proposed);
                        SaveConfig();
                        return Ok(proposed.Name + " blocked: " + proposed.FormatWindow(), 0);
                    }

                    case "removeApp":
                        if (config.IsLocked()) return Fail("The vault is locked. Blocked apps can't be removed.");
                        if (config.Apps.RemoveAll(a => a.Exe == r.Exe) > 0) SaveConfig();
                        return Ok(null, 0);

                    case "lockForever":
                        if (config.IsLocked()) return Fail("The vault is already locked.");
                        config.LockMode = LockModes.Forever;
                        config.PwdHash = null; config.PwdSalt = null;
                        SaveConfig();
                        return Ok("Vault sealed forever.", 0);

                    case "lockRandom":
                    {
                        if (config.IsLocked()) return Fail("The vault is already locked.");
                        string hash, salt;
                        VaultCrypto.CreateUnreachableKey(out hash, out salt);
                        config.LockMode = LockModes.RandomPassword;
                        config.PwdHash = hash; config.PwdSalt = salt;
                        SaveConfig();
                        return Ok("Vault sealed with an unreachable key.", 0);
                    }

                    case "unlock":
                        if (config.LockMode != LockModes.RandomPassword) return Fail("This vault can't be unlocked with a key.");
                        if (!VaultCrypto.Verify(r.Value, config.PwdHash, config.PwdSalt)) return Fail("Invalid key.");
                        config.LockMode = LockModes.None;
                        config.PwdHash = null; config.PwdSalt = null;
                        SaveConfig();
                        return Ok("Vault unlocked.", 0);

                    default:
                        return Fail("Unknown command: " + r.Cmd);
                }
            }
        }

        Response Ok(string message, long since)
        {
            DateTime now = DateTime.Now;
            var status = new StatusDto
            {
                Version = Rules.Version,
                LockMode = config.LockMode,
                Domains = config.Domains.OrderBy(d => d, StringComparer.Ordinal).ToList(),
                Apps = config.Apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Select(a => new AppRuleView
                {
                    Exe = a.Exe, Name = a.Name, Window = a.FormatWindow(),
                    Scheduled = a.IsScheduled(), ActiveNow = a.IsActiveAt(now)
                }).ToList(),
                HostsOk = hostsOk,
                DohPolicyOk = dohOk,
                HostsError = hostsError,
                Events = events.Where(e => e.Id > since).ToList()
            };
            return new Response { Ok = true, Message = message, Status = status };
        }

        static Response Fail(string error) { return new Response { Ok = false, Error = error }; }

        // ------------------------------------------------------------ helpers

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        static extern uint DnsFlushResolverCache();

        static void FlushDns()
        {
            try { DnsFlushResolverCache(); } catch (Exception) { }
        }

        static void RunQuiet(string exe, string args)
        {
            var psi = new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false };
            using (var p = Process.Start(psi)) p.WaitForExit(10000);
        }

        static void Log(string msg)
        {
            try { EventLog.WriteEntry("IronLockSvc", msg, EventLogEntryType.Warning); } catch (Exception) { }
        }

        /// Called by uninstall.ps1 (as Administrator) once the service is gone: removes the hosts
        /// entries and browser policies. Refuses if the vault is still locked.
        public static int Cleanup()
        {
            var c = LoadConfig();
            if (c.IsLocked()) { Console.Error.WriteLine("Vault is locked; refusing to clean up."); return 2; }
            string current = File.Exists(HostsPath) ? File.ReadAllText(HostsPath) : "";
            string wanted = Rules.ApplyHostsBlock(current, new List<string>());
            if (wanted != current) File.WriteAllText(HostsPath, wanted, new UTF8Encoding(false));
            FlushDns();
            RemoveBrowserPolicies();
            return 0;
        }
    }

    public static class SelfTest
    {
        static int failures;

        static void Check(bool cond, string what)
        {
            Console.WriteLine((cond ? "PASS  " : "FAIL  ") + what);
            if (!cond) failures++;
        }

        public static int Run()
        {
            Check(Rules.NormalizeDomain("https://www.YouTube.com/watch?v=1") == "youtube.com", "normalize full URL");
            Check(Rules.NormalizeDomain("m.facebook.com:443/") == "facebook.com", "normalize m. + port");
            Check(Rules.NormalizeDomain("user:pw@reddit.com.") == "reddit.com", "normalize userinfo + trailing dot");
            Check(Rules.IsValidDomain("youtube.com") && !Rules.IsValidDomain("localhost") && !Rules.IsValidDomain("bad domain.com"), "domain validation");
            Check(Rules.NormalizeExe("C:\\Games\\Steam.EXE") == "steam.exe" && Rules.NormalizeExe("discord") == "discord.exe", "exe normalize");
            Check(Rules.IsProtectedExe("explorer.exe") && !Rules.IsProtectedExe("steam.exe"), "protected exes");

            var morning = new AppRule { Exe = "a.exe", Start = 360, End = 540 };
            Check(morning.IsActiveAt(new DateTime(2026, 1, 1, 7, 0, 0)) && !morning.IsActiveAt(new DateTime(2026, 1, 1, 9, 0, 0)), "same-day window");
            var night = new AppRule { Exe = "a.exe", Start = 1320, End = 360 };
            Check(night.IsActiveAt(new DateTime(2026, 1, 1, 23, 30, 0)) && night.IsActiveAt(new DateTime(2026, 1, 1, 5, 0, 0))
                  && !night.IsActiveAt(new DateTime(2026, 1, 1, 12, 0, 0)), "overnight window");
            Check(new AppRule { Exe = "a.exe" }.IsActiveAt(DateTime.Now), "24/7 rule always active");
            Check(Rules.FormatMinutes(0) == "12:00 AM" && Rules.FormatMinutes(13 * 60 + 5) == "1:05 PM", "time format");

            var always = new AppRule { Exe = "a.exe" };
            Check(Rules.LockedChangeAllowed(null, morning), "locked: new rule allowed");
            Check(Rules.LockedChangeAllowed(morning, always), "locked: scheduled -> 24/7 allowed");
            Check(!Rules.LockedChangeAllowed(always, morning), "locked: 24/7 -> scheduled refused");
            Check(!Rules.LockedChangeAllowed(morning, night), "locked: schedule change refused");

            string hosts = "127.0.0.1 localhost\r\n";
            string withBlock = Rules.ApplyHostsBlock(hosts, new List<string> { "youtube.com" });
            Check(withBlock.Contains("0.0.0.0 youtube.com\r\n") && withBlock.Contains("0.0.0.0 www.youtube.com\r\n")
                  && withBlock.Contains(":: m.youtube.com\r\n"), "hosts block written");
            Check(Rules.ApplyHostsBlock(withBlock, new List<string> { "youtube.com" }) == withBlock, "hosts block idempotent");
            Check(Rules.ApplyHostsBlock(withBlock, new List<string>()) == hosts, "hosts block removed cleanly");

            string hash, salt;
            VaultCrypto.CreateUnreachableKey(out hash, out salt);
            Check(Convert.FromBase64String(hash).Length == 32 && Convert.FromBase64String(salt).Length == 16, "unreachable key hashed");
            Check(!VaultCrypto.Verify("guess", hash, salt), "wrong key rejected");
            byte[] s = new byte[16];
            string known = Convert.ToBase64String(VaultCrypto.Pbkdf2(Encoding.UTF8.GetBytes("Abc123"), s));
            Check(VaultCrypto.Verify("Abc123", known, Convert.ToBase64String(s)), "right key accepted");

            Console.WriteLine(failures == 0 ? "\nAll checks passed." : "\n" + failures + " check(s) failed.");
            return failures == 0 ? 0 : 1;
        }
    }
}
