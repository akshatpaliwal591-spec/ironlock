// IronLock for Windows - the control window and tray icon (runs as the normal user, no admin needed).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace IronLock
{
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(13, 17, 23);
        public static readonly Color Card = Color.FromArgb(22, 27, 34);
        public static readonly Color Stroke = Color.FromArgb(48, 54, 61);
        public static readonly Color Text = Color.FromArgb(230, 237, 243);
        public static readonly Color Muted = Color.FromArgb(139, 148, 158);
        public static readonly Color Emerald = Color.FromArgb(46, 160, 67);
        public static readonly Color EmeraldText = Color.FromArgb(63, 185, 80);
        public static readonly Color Red = Color.FromArgb(218, 54, 51);
        public static readonly Color Amber = Color.FromArgb(210, 153, 34);
        public static readonly Font Body = new Font("Segoe UI", 9.75f);
        public static readonly Font Bold = new Font("Segoe UI Semibold", 9.75f);
        public static readonly Font Title = new Font("Segoe UI Semibold", 20f);
        public static readonly Font Section = new Font("Segoe UI Semibold", 8.5f);

        public static Button MakeButton(string text, Color fill)
        {
            var b = new Button
            {
                Text = text, FlatStyle = FlatStyle.Flat, BackColor = fill, ForeColor = Text, Font = Bold,
                Height = 34, Cursor = Cursors.Hand, AutoSize = false, UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderColor = fill == Card ? Stroke : fill;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        public static Label MakeLabel(string text, Font font, Color color)
        {
            return new Label { Text = text, Font = font, ForeColor = color, AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
        }

        /// Draws the IronLock shield-and-padlock logo.
        public static Bitmap Logo(int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float s = size / 64f;
                using (var shield = new GraphicsPath())
                {
                    shield.AddBezier(32 * s, 3 * s, 42 * s, 9 * s, 52 * s, 10 * s, 58 * s, 10 * s);
                    shield.AddLine(58 * s, 10 * s, 58 * s, 30 * s);
                    shield.AddBezier(58 * s, 30 * s, 58 * s, 46 * s, 46 * s, 56 * s, 32 * s, 62 * s);
                    shield.AddBezier(32 * s, 62 * s, 18 * s, 56 * s, 6 * s, 46 * s, 6 * s, 30 * s);
                    shield.AddLine(6 * s, 30 * s, 6 * s, 10 * s);
                    shield.AddBezier(6 * s, 10 * s, 12 * s, 10 * s, 22 * s, 9 * s, 32 * s, 3 * s);
                    shield.CloseFigure();
                    using (var brush = new LinearGradientBrush(new RectangleF(0, 0, size, size),
                        Color.FromArgb(63, 220, 110), Color.FromArgb(20, 120, 60), 90f))
                        g.FillPath(brush, shield);
                }
                using (var dark = new SolidBrush(Color.FromArgb(13, 17, 23)))
                using (var pen = new Pen(Color.FromArgb(13, 17, 23), Math.Max(1.5f, 5 * s)))
                {
                    g.DrawArc(pen, 23 * s, 17 * s, 18 * s, 20 * s, 180, 180);       // shackle
                    g.FillRectangle(dark, 19 * s, 27 * s, 26 * s, 20 * s);           // body
                    using (var hole = new SolidBrush(Color.FromArgb(63, 200, 100)))
                        g.FillEllipse(hole, 29 * s, 32 * s, 6 * s, 6 * s);
                }
            }
            return bmp;
        }

        /// Writes a multi-size .ico (PNG-compressed entries) for the build's exe icon.
        public static void WriteIco(string path)
        {
            int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
            var pngs = new List<byte[]>();
            foreach (int sz in sizes)
                using (var bmp = Logo(sz))
                using (var ms = new MemoryStream()) { bmp.Save(ms, ImageFormat.Png); pngs.Add(ms.ToArray()); }
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                    w.Write(pngs[i].Length); w.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (var p in pngs) w.Write(p);
            }
        }
    }

    public class MainForm : Form
    {
        readonly NotifyIcon tray;
        readonly Label lockPill, svcLabel, hostsLabel, dohLabel, countLabel, footer;
        readonly TextBox domainBox;
        readonly ListView rules;
        readonly Button addDomainBtn, addAppBtn, removeBtn, sealBtn, keyLockBtn, unlockBtn;
        readonly System.Windows.Forms.Timer poll;
        StatusDto last;
        long lastEventId = -1;
        bool busy, reallyExit;
        readonly bool startHidden;

        public MainForm(bool startHidden)
        {
            this.startHidden = startHidden;
            Text = "IronLock";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(600, 760);
            StartPosition = FormStartPosition.CenterScreen;
            using (var bmp = Theme.Logo(64)) Icon = Icon.FromHandle(bmp.GetHicon());

            int x = 24, w = 552, y = 18;

            var logo = new PictureBox { Image = Theme.Logo(48), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(x, y, 48, 48) };
            Controls.Add(logo);
            var title = Theme.MakeLabel("IronLock", Theme.Title, Theme.Text);
            title.Location = new Point(x + 58, y - 2);
            Controls.Add(title);
            var sub = Theme.MakeLabel("Website & app blocker for Windows", Theme.Body, Theme.Muted);
            sub.Location = new Point(x + 62, y + 36);
            Controls.Add(sub);
            y += 66;

            lockPill = new Label { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Bold, Bounds = new Rectangle(x, y, w, 32) };
            Controls.Add(lockPill);
            y += 44;

            AddSection("PROTECTION", x, ref y);
            svcLabel = AddStatusLine(x, ref y);
            hostsLabel = AddStatusLine(x, ref y);
            dohLabel = AddStatusLine(x, ref y);
            y += 10;

            AddSection("BLOCK A WEBSITE", x, ref y);
            domainBox = new TextBox
            {
                BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 11f), Bounds = new Rectangle(x, y, w - 150, 30)
            };
            domainBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddDomain(); } };
            Controls.Add(domainBox);
            addDomainBtn = Theme.MakeButton("Block Website", Theme.Emerald);
            addDomainBtn.Bounds = new Rectangle(x + w - 140, y - 1, 140, 32);
            addDomainBtn.Click += (s, e) => AddDomain();
            Controls.Add(addDomainBtn);
            y += 42;

            AddSection("BLOCK AN APP", x, ref y);
            addAppBtn = Theme.MakeButton("Choose an App to Block…", Theme.Card);
            addAppBtn.Bounds = new Rectangle(x, y, w, 34);
            addAppBtn.Click += (s, e) => AddApp();
            Controls.Add(addAppBtn);
            y += 46;

            AddSection("BLOCKLIST", x, ref y);
            countLabel = Theme.MakeLabel("", Theme.Section, Theme.Muted);
            countLabel.Location = new Point(x + w - 80, y - 20);
            Controls.Add(countLabel);
            rules = new ListView
            {
                View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable,
                BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle,
                Bounds = new Rectangle(x, y, w, 220), MultiSelect = false, OwnerDraw = true, ShowItemToolTips = true
            };
            rules.Columns.Add("Rule", 170);
            rules.Columns.Add("Type & schedule", 250);
            rules.Columns.Add("Now", 128);
            rules.DrawColumnHeader += (s, e) =>
            {
                using (var b = new SolidBrush(Theme.Bg)) e.Graphics.FillRectangle(b, e.Bounds);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, Theme.Section, Rectangle.Inflate(e.Bounds, -6, 0), Theme.Muted,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
            };
            rules.DrawItem += (s, e) => { };
            rules.DrawSubItem += DrawRuleCell;
            rules.SelectedIndexChanged += (s, e) => UpdateButtons();
            Controls.Add(rules);
            y += 228;

            removeBtn = Theme.MakeButton("Remove Selected", Theme.Card);
            removeBtn.Bounds = new Rectangle(x, y, 170, 32);
            removeBtn.Click += (s, e) => RemoveSelected();
            Controls.Add(removeBtn);
            y += 46;

            AddSection("VAULT LOCK", x, ref y);
            sealBtn = Theme.MakeButton("Seal Forever", Theme.Red);
            sealBtn.Bounds = new Rectangle(x, y, (w - 10) / 2, 36);
            sealBtn.Click += (s, e) => SealForever();
            Controls.Add(sealBtn);
            keyLockBtn = Theme.MakeButton("Lock with Unreachable Key", Theme.Card);
            keyLockBtn.Bounds = new Rectangle(x + (w - 10) / 2 + 10, y, (w - 10) / 2, 36);
            keyLockBtn.Click += (s, e) => LockWithKey();
            Controls.Add(keyLockBtn);
            unlockBtn = Theme.MakeButton("Enter Vault Key", Theme.Card);
            unlockBtn.Bounds = new Rectangle(x, y, w, 36);
            unlockBtn.Click += (s, e) => EnterKey();
            Controls.Add(unlockBtn);
            y += 48;

            footer = new Label { AutoSize = false, ForeColor = Theme.Muted, Bounds = new Rectangle(x, y, w, 40) };
            Controls.Add(footer);

            tray = new NotifyIcon { Icon = Icon, Text = "IronLock", Visible = true };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open IronLock", null, (s, e) => ShowWindow());
            menu.Items.Add("Close this window (blocking keeps running)", null, (s, e) => { reallyExit = true; Close(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => ShowWindow();

            poll = new System.Windows.Forms.Timer { Interval = 2000 };
            poll.Tick += (s, e) => RefreshStatus(null);
            poll.Start();
            RefreshStatus(null);
        }

        protected override void SetVisibleCore(bool value)
        {
            // Start in the tray when launched at sign-in.
            if (startHidden && !IsHandleCreated) { CreateHandle(); value = false; }
            base.SetVisibleCore(value);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                tray.ShowBalloonTip(3000, "IronLock is still protecting you",
                    "Blocking runs in the background service. Open IronLock from the tray icon.", ToolTipIcon.Info);
                return;
            }
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        public void ShowWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void AddSection(string text, int x, ref int y)
        {
            var l = Theme.MakeLabel(text, Theme.Section, Theme.Muted);
            l.Location = new Point(x, y);
            Controls.Add(l);
            y += 22;
        }

        Label AddStatusLine(int x, ref int y)
        {
            var l = Theme.MakeLabel("", Theme.Body, Theme.Muted);
            l.Location = new Point(x, y);
            Controls.Add(l);
            y += 24;
            return l;
        }

        void DrawRuleCell(object sender, DrawListViewSubItemEventArgs e)
        {
            bool sel = e.Item.Selected;
            using (var b = new SolidBrush(sel ? Color.FromArgb(33, 58, 43) : Theme.Card)) e.Graphics.FillRectangle(b, e.Bounds);
            Color color = Theme.Text;
            if (e.ColumnIndex == 1) color = Theme.Muted;
            if (e.ColumnIndex == 2)
                color = e.SubItem.Text.StartsWith("BLOCKED") ? Theme.EmeraldText : (e.SubItem.Text == "LOCKED" ? Theme.Amber : Theme.Muted);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.ColumnIndex == 0 ? Theme.Bold : Theme.Body,
                Rectangle.Inflate(e.Bounds, -6, 0), color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        // ------------------------------------------------------------ service calls

        async void RefreshStatus(Response fromAction)
        {
            if (busy && fromAction == null) return;
            Response r = fromAction ?? await Task.Run(() => Pipe.Send(new Request { Cmd = "status", Since = Math.Max(0, lastEventId) }, 800));
            if (IsDisposed) return;
            if (r == null || r.Status == null)
            {
                if (fromAction == null) ShowStatus(null);
                return;
            }
            ShowStatus(r.Status);
        }

        async Task<Response> Call(Request req)
        {
            busy = true;
            UseWaitCursor = true;
            try
            {
                var r = await Task.Run(() => Pipe.Send(req, 3000));
                if (r == null)
                {
                    MessageBox.Show(this, "The IronLock service isn't running. Run install.ps1 (as Administrator) to install it.",
                        "IronLock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }
                if (!r.Ok)
                {
                    MessageBox.Show(this, r.Error, "IronLock", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return r;
                }
                if (!string.IsNullOrEmpty(r.Message)) footer.Text = r.Message;
                var st = await Task.Run(() => Pipe.Send(new Request { Cmd = "status", Since = Math.Max(0, lastEventId) }, 3000));
                if (st != null && st.Status != null) ShowStatus(st.Status);
                return r;
            }
            finally
            {
                busy = false;
                UseWaitCursor = false;
            }
        }

        void ShowStatus(StatusDto st)
        {
            last = st;
            if (st == null)
            {
                lockPill.Text = "SERVICE NOT RUNNING • RUN install.ps1 AS ADMINISTRATOR";
                lockPill.BackColor = Color.FromArgb(70, 40, 20);
                lockPill.ForeColor = Theme.Text;
                svcLabel.Text = "○  Blocking service: not running";
                svcLabel.ForeColor = Theme.Red;
                hostsLabel.Text = "○  Website filter: unknown";
                hostsLabel.ForeColor = Theme.Muted;
                dohLabel.Text = "○  Browser secure-DNS bypass: unknown";
                dohLabel.ForeColor = Theme.Muted;
                UpdateButtons();
                return;
            }

            switch (st.LockMode)
            {
                case LockModes.Forever:
                    lockPill.Text = "SEALED FOREVER • PERMANENT ENFORCEMENT";
                    lockPill.BackColor = Color.FromArgb(90, 29, 29);
                    break;
                case LockModes.RandomPassword:
                    lockPill.Text = "SEALED • UNREACHABLE 32-CHAR CRYPTO KEY";
                    lockPill.BackColor = Color.FromArgb(90, 29, 29);
                    break;
                default:
                    lockPill.Text = "VAULT UNLOCKED • CONFIGURE & TEST RULES";
                    lockPill.BackColor = Color.FromArgb(18, 61, 33);
                    break;
            }
            lockPill.ForeColor = Theme.Text;

            SetLine(svcLabel, true, "Blocking service: running (v" + st.Version + ")", "");
            SetLine(hostsLabel, st.HostsOk, "Website filter (hosts file): active",
                "Website filter: error – " + (st.HostsError ?? "unknown"));
            SetLine(dohLabel, st.DohPolicyOk,
                st.Domains.Count > 0 ? "Browser secure-DNS bypass: closed (Chrome, Edge, Brave, Firefox…)" : "Browser secure-DNS bypass: not needed yet",
                "Browser policy: could not be set");

            bool locked = st.LockMode != LockModes.None;
            string selected = rules.SelectedItems.Count > 0 ? (string)rules.SelectedItems[0].Tag : null;
            rules.BeginUpdate();
            rules.Items.Clear();
            foreach (var d in st.Domains)
            {
                var it = new ListViewItem(new[] { d, "Website • all browsers", locked ? "LOCKED" : "BLOCKED" }) { Tag = "d:" + d };
                rules.Items.Add(it);
            }
            foreach (var a in st.Apps)
            {
                string kind = a.Scheduled ? "App • daily " + a.Window : "App • always (24/7)";
                string now = a.ActiveNow ? "BLOCKED NOW" : "OPEN NOW";
                var it = new ListViewItem(new[] { a.Name, kind, now }) { Tag = "a:" + a.Exe, ToolTipText = a.Exe };
                rules.Items.Add(it);
            }
            foreach (ListViewItem it in rules.Items)
                if ((string)it.Tag == selected) it.Selected = true;
            rules.EndUpdate();
            countLabel.Text = (st.Domains.Count + st.Apps.Count) + " active";

            // Blocked-app notices, like IronLock's "Blocked" screen on Android.
            if (st.Events != null && st.Events.Count > 0)
            {
                var ev = st.Events.Last();
                if (lastEventId >= 0)
                {
                    string until = string.IsNullOrEmpty(ev.Until) ? "It's blocked 24/7." : "It unlocks at " + ev.Until + ".";
                    tray.ShowBalloonTip(4000, ev.Name + " is blocked by IronLock", until + " Stay focused.", ToolTipIcon.Warning);
                }
                lastEventId = Math.Max(lastEventId, st.Events.Max(e => e.Id));
            }
            else if (lastEventId < 0) lastEventId = 0;

            UpdateButtons();
        }

        static void SetLine(Label l, bool ok, string okText, string badText)
        {
            l.Text = (ok ? "✓  " : "○  ") + (ok ? okText : badText);
            l.ForeColor = ok ? Theme.EmeraldText : Theme.Amber;
        }

        void UpdateButtons()
        {
            bool up = last != null;
            string mode = up ? last.LockMode : LockModes.None;
            bool locked = mode != LockModes.None;
            addDomainBtn.Enabled = up;
            addAppBtn.Enabled = up;
            removeBtn.Enabled = up && !locked && rules.SelectedItems.Count > 0;
            removeBtn.Text = locked ? "Locked – rules can't be removed" : "Remove Selected";
            removeBtn.Width = locked ? 260 : 170;
            sealBtn.Visible = keyLockBtn.Visible = !locked;
            sealBtn.Enabled = keyLockBtn.Enabled = up;
            unlockBtn.Visible = mode == LockModes.RandomPassword;
            if (!locked && up && string.IsNullOrEmpty(footer.Text))
                footer.Text = "Tip: test your rules first. Once you lock the vault, rules can only be added, never removed.";
        }

        // ------------------------------------------------------------ actions

        async void AddDomain()
        {
            string raw = domainBox.Text.Trim();
            if (raw.Length == 0) return;
            var r = await Call(new Request { Cmd = "addDomain", Value = raw });
            if (r != null && r.Ok) domainBox.Clear();
        }

        async void AddApp()
        {
            using (var dlg = new AddAppDialog())
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                await Call(new Request { Cmd = "addApp", Exe = dlg.ExeName, Name = dlg.FriendlyName, Start = dlg.StartMinutes, End = dlg.EndMinutes });
            }
        }

        async void RemoveSelected()
        {
            if (rules.SelectedItems.Count == 0) return;
            string tag = (string)rules.SelectedItems[0].Tag;
            string value = tag.Substring(2);
            await Call(new Request { Cmd = tag.StartsWith("d:") ? "removeDomain" : "removeApp", Value = value, Exe = value });
        }

        async void SealForever()
        {
            var ok = MessageBox.Show(this,
                "Once sealed forever, blocked websites, apps and schedules can NEVER be removed or loosened, " +
                "and the IronLock service can't be stopped or uninstalled.\n\nYou can still add new rules later.\n\nSeal the vault forever?",
                "Seal Vault Forever?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (ok == DialogResult.OK) await Call(new Request { Cmd = "lockForever" });
        }

        async void LockWithKey()
        {
            var ok = MessageBox.Show(this,
                "IronLock will generate a random 32-character key, store only its PBKDF2-SHA256 hash, and wipe the key " +
                "from memory immediately. Nobody - not you, not IronLock - can ever see or recover it.\n\n" +
                "In practice this is as permanent as Seal Forever.\n\nLock the vault?",
                "Lock with Unreachable Key?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (ok == DialogResult.OK) await Call(new Request { Cmd = "lockRandom" });
        }

        async void EnterKey()
        {
            using (var dlg = new KeyDialog())
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                await Call(new Request { Cmd = "unlock", Value = dlg.Key });
            }
        }
    }

    public class AddAppDialog : Form
    {
        readonly ListBox list;
        readonly RadioButton always, morning, custom;
        readonly DateTimePicker startPick, endPick;
        readonly List<KeyValuePair<string, string>> apps = new List<KeyValuePair<string, string>>(); // (name, exe)

        public string ExeName { get; private set; }
        public string FriendlyName { get; private set; }
        public int StartMinutes { get; private set; }
        public int EndMinutes { get; private set; }

        public AddAppDialog()
        {
            Text = "Block an App";
            BackColor = Theme.Bg; ForeColor = Theme.Text; Font = Theme.Body;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(460, 560);
            ShowInTaskbar = false;

            int x = 18, w = 424, y = 14;
            var l1 = Theme.MakeLabel("Open apps (or browse for any program):", Theme.Bold, Theme.Text);
            l1.Location = new Point(x, y); Controls.Add(l1); y += 26;

            list = new ListBox { BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Bounds = new Rectangle(x, y, w, 230), IntegralHeight = false };
            Controls.Add(list); y += 238;

            var browse = Theme.MakeButton("Browse for a program (.exe)…", Theme.Card);
            browse.Bounds = new Rectangle(x, y, w, 32);
            browse.Click += (s, e) => Browse();
            Controls.Add(browse); y += 46;

            var l2 = Theme.MakeLabel("Block schedule:", Theme.Bold, Theme.Text);
            l2.Location = new Point(x, y); Controls.Add(l2); y += 26;
            always = MakeRadio("Always blocked (24/7)", x, ref y); always.Checked = true;
            morning = MakeRadio("Morning Focus (6:00 AM – 9:00 AM daily)", x, ref y);
            custom = MakeRadio("Custom daily time period", x, ref y);

            startPick = MakeTimePicker(x + 24, y, 6);
            endPick = MakeTimePicker(x + 220, y, 9);
            var dash = Theme.MakeLabel("blocked from              until", Theme.Body, Theme.Muted);
            dash.Location = new Point(x + 24, y - 20);
            Controls.Add(dash);
            y += 46;
            custom.CheckedChanged += (s, e) => { startPick.Enabled = endPick.Enabled = custom.Checked; };
            startPick.Enabled = endPick.Enabled = false;

            var ok = Theme.MakeButton("Block App", Theme.Emerald);
            ok.Bounds = new Rectangle(x + w - 240, y, 120, 34);
            ok.Click += (s, e) => Accept();
            Controls.Add(ok);
            var cancel = Theme.MakeButton("Cancel", Theme.Card);
            cancel.Bounds = new Rectangle(x + w - 110, y, 110, 34);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);
            CancelButton = cancel;

            LoadRunningApps();
        }

        RadioButton MakeRadio(string text, int x, ref int y)
        {
            var r = new RadioButton { Text = text, ForeColor = Theme.Text, AutoSize = true, Location = new Point(x, y) };
            Controls.Add(r);
            y += 28;
            return r;
        }

        DateTimePicker MakeTimePicker(int x, int y, int hour)
        {
            var p = new DateTimePicker
            {
                Format = DateTimePickerFormat.Custom, CustomFormat = "h:mm tt", ShowUpDown = true,
                Bounds = new Rectangle(x, y + 4, 170, 28), Value = DateTime.Today.AddHours(hour)
            };
            Controls.Add(p);
            return p;
        }

        void LoadRunningApps()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    string exe = p.ProcessName + ".exe";
                    if (Rules.IsProtectedExe(exe) || !seen.Add(exe)) continue;
                    string name = null;
                    try { name = p.MainModule.FileVersionInfo.FileDescription; } catch (Exception) { }
                    if (string.IsNullOrWhiteSpace(name)) name = string.IsNullOrWhiteSpace(p.MainWindowTitle) ? p.ProcessName : p.MainWindowTitle;
                    apps.Add(new KeyValuePair<string, string>(name.Trim(), exe.ToLowerInvariant()));
                }
                catch (Exception) { }
                finally { p.Dispose(); }
            }
            apps.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            foreach (var a in apps) list.Items.Add(a.Key + "   (" + a.Value + ")");
        }

        void Browse()
        {
            using (var ofd = new OpenFileDialog { Filter = "Programs (*.exe)|*.exe", Title = "Choose a program to block" })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                string name = null;
                try { name = FileVersionInfo.GetVersionInfo(ofd.FileName).FileDescription; } catch (Exception) { }
                if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(ofd.FileName);
                apps.Insert(0, new KeyValuePair<string, string>(name.Trim(), Path.GetFileName(ofd.FileName).ToLowerInvariant()));
                list.Items.Insert(0, apps[0].Key + "   (" + apps[0].Value + ")");
                list.SelectedIndex = 0;
            }
        }

        void Accept()
        {
            if (list.SelectedIndex < 0)
            {
                MessageBox.Show(this, "Pick an app from the list, or browse for a program.", "IronLock");
                return;
            }
            var pick = apps[list.SelectedIndex];
            FriendlyName = pick.Key;
            ExeName = pick.Value;
            if (always.Checked) { StartMinutes = -1; EndMinutes = -1; }
            else if (morning.Checked) { StartMinutes = 6 * 60; EndMinutes = 9 * 60; }
            else
            {
                StartMinutes = startPick.Value.Hour * 60 + startPick.Value.Minute;
                EndMinutes = endPick.Value.Hour * 60 + endPick.Value.Minute;
                if (StartMinutes == EndMinutes)
                {
                    MessageBox.Show(this, "Start and end time must be different.", "IronLock");
                    return;
                }
            }
            DialogResult = DialogResult.OK;
        }
    }

    public class KeyDialog : Form
    {
        readonly TextBox box;
        public string Key { get { return box.Text.Trim(); } }

        public KeyDialog()
        {
            Text = "Enter Vault Key";
            BackColor = Theme.Bg; ForeColor = Theme.Text; Font = Theme.Body;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false;
            ClientSize = new Size(420, 140);
            var l = Theme.MakeLabel("32-character alphanumeric key:", Theme.Body, Theme.Muted);
            l.Location = new Point(16, 14); Controls.Add(l);
            box = new TextBox { Bounds = new Rectangle(16, 40, 388, 28), BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 11f) };
            Controls.Add(box);
            var ok = Theme.MakeButton("Verify", Theme.Emerald);
            ok.Bounds = new Rectangle(184, 90, 110, 34); ok.DialogResult = DialogResult.OK; Controls.Add(ok);
            var cancel = Theme.MakeButton("Cancel", Theme.Card);
            cancel.Bounds = new Rectangle(304, 90, 100, 34); cancel.DialogResult = DialogResult.Cancel; Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";

            if (cmd == "--write-icon" && args.Length > 1) { Theme.WriteIco(args[1]); return 0; }

            // Used by uninstall.ps1: exit code 0 = unlocked, 2 = locked, 3 = service unreachable.
            if (cmd == "--query-lock")
            {
                var r = Pipe.Send(new Request { Cmd = "status" }, 3000);
                if (r == null || r.Status == null) return 3;
                return r.Status.LockMode == LockModes.None ? 0 : 2;
            }

            bool created;
            using (var mutex = new Mutex(true, "Local\\IronLockUI", out created))
            using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\IronLockUIShow"))
            {
                if (!created)
                {
                    if (cmd != "--tray") showSignal.Set();   // bring the running window forward
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var form = new MainForm(cmd == "--tray");
                var waiter = new Thread(() =>
                {
                    while (showSignal.WaitOne())
                    {
                        try { form.BeginInvoke(new Action(form.ShowWindow)); } catch (Exception) { return; }
                    }
                }) { IsBackground = true };
                waiter.Start();
                Application.Run(form);
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }
}
