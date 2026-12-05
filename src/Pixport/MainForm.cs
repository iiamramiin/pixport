using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Media;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Pixport.Core;
using Pixport.Device;
using Pixport.Native;

namespace Pixport
{
    internal sealed class MainForm : Form
    {
        // ---- look
        private static readonly Color Accent = Color.FromArgb(0, 103, 192);
        private static readonly Color AccentHover = Color.FromArgb(0, 90, 170);
        private static readonly Color AccentDown = Color.FromArgb(0, 76, 145);
        private static readonly Color Disabled = Color.FromArgb(204, 204, 204);
        private static readonly Color TextMain = Color.FromArgb(27, 27, 27);
        private static readonly Color TextDim = Color.FromArgb(96, 96, 96);
        private static readonly Color Good = Color.FromArgb(16, 124, 16);
        private static readonly Color Warn = Color.FromArgb(157, 93, 0);
        private static readonly Color Bad = Color.FromArgb(196, 43, 28);
        private static readonly Color Line = Color.FromArgb(229, 229, 229);
        private static readonly Color PanelBack = Color.FromArgb(246, 246, 246);
        private const int ContentWidth = 560;
        private const string PhoneGlyph = ""; // Segoe MDL2 Assets: CellPhone

        private readonly float scale;
        private readonly Font baseFont = new Font("Segoe UI", 9.75f);
        private readonly Font smallFont = new Font("Segoe UI", 9f);
        private readonly Font titleFont = new Font("Segoe UI Semibold", 17f);
        private readonly Font headerFont = new Font("Segoe UI Semibold", 10.5f);
        private readonly Font nameFont = new Font("Segoe UI Semibold", 12f);
        private readonly Font statusFont = new Font("Segoe UI Semibold", 11.5f);
        private readonly Font glyphFont = new Font("Segoe MDL2 Assets", 26f);

        // ---- state
        private readonly DeviceThread deviceThread = new DeviceThread();
        private readonly AppSettings settings = AppSettings.Load();
        private readonly System.Windows.Forms.Timer pollTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        private List<PhoneInfo> phones = new List<PhoneInfo>();
        private string deviceError;
        private bool polling, busy, showingResult, closeWhenStopped;
        private CancellationTokenSource cts;
        private string lastLogPath;
        private string runPlan; // e.g. "Backing up the oldest 50% of your library", shown while copying

        // ---- controls
        private Label deviceGlyph, deviceTitle, deviceDetail, destNote, statusTitle, statusDetail;
        private ComboBox deviceCombo, layoutCombo, filterCombo;
        private TextBox destBox;
        private Button browseButton, openButton, backupButton, stopButton;
        private CheckBox onlyNewCheck;
        private ComboBox amountCombo;
        private NumericUpDown percentBox;
        private Label percentLabel;
        private RadioButton oldestRadio, newestRadio;
        private RadioButton copyRadio, moveRadio;
        private bool MoveMode => moveRadio != null && moveRadio.Checked;
        private readonly ToolTip tips = new ToolTip { AutoPopDelay = 15000 };
        private ProgressBar progressBar;
        private LinkLabel logLink, helpLink;

        private readonly bool demo;

        public MainForm(bool demo = false)
        {
            this.demo = demo;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = Math.Max(1f, g.DpiX / 96f);

            SuspendLayout();
            Text = AppSettings.AppName + " - iPhone photo backup" + (demo ? "  [demo mode]" : "");
            Font = baseFont;
            BackColor = Color.White;
            ForeColor = TextMain;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowOnly;
            try { Icon = LoadAppIcon(); } catch (Exception) { }

            BuildLayout();
            ResumeLayout(true);

            pollTimer.Tick += (s, e) => Poll();
            Shown += (s, e) => { Poll(); pollTimer.Start(); };
            ShowPhones();
            ShowIdleStatus();
            RefreshControls();
        }

        private int S(int px) => (int)Math.Round(px * scale);

        // ================================================================== layout

        private void BuildLayout()
        {
            int width = S(ContentWidth);
            var root = new TableLayoutPanel
            {
                ColumnCount = 1,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(S(28), S(22), S(28), S(18)),
                Margin = new Padding(0),
                BackColor = Color.White,
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width));

            // Header
            Add(root, MakeLabel(AppSettings.AppName, titleFont, TextMain, width, new Padding(0)));
            Add(root, MakeLabel("Backs up the photos and videos from your iPhone to this PC.",
                                baseFont, TextDim, width, new Padding(0, S(2), 0, S(16))));

            // 1. Phone
            Add(root, SectionHeader("1", "Connect your iPhone"));
            var phonePanel = new TableLayoutPanel
            {
                ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
                BackColor = PanelBack, Padding = new Padding(S(10), S(10), S(12), S(10)), Margin = new Padding(0, S(6), 0, S(18)),
            };
            phonePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(58)));
            phonePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            deviceGlyph = new Label
            {
                Font = glyphFont, Text = PhoneGlyph, AutoSize = false, Size = new Size(S(48), S(56)),
                TextAlign = ContentAlignment.MiddleCenter, ForeColor = TextDim, Margin = new Padding(0), UseMnemonic = false,
            };
            phonePanel.Controls.Add(deviceGlyph, 0, 0);
            int textWidth = width - S(58) - S(22);
            var phoneText = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0), Dock = DockStyle.Fill,
            };
            deviceTitle = MakeLabel("", nameFont, TextMain, textWidth, new Padding(0, S(2), 0, 0));
            deviceDetail = MakeLabel("", baseFont, TextDim, textWidth, new Padding(0, S(2), 0, 0));
            deviceCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Width = Math.Min(textWidth, S(380)),
                Margin = new Padding(0, S(6), 0, 0), Visible = false,
            };
            deviceCombo.SelectedIndexChanged += (s, e) => { ShowPhones(); RefreshControls(); };
            phoneText.Controls.Add(deviceTitle);
            phoneText.Controls.Add(deviceDetail);
            phoneText.Controls.Add(deviceCombo);
            phonePanel.Controls.Add(phoneText, 1, 0);
            Add(root, phonePanel);

            // 2. Destination
            Add(root, SectionHeader("2", "Choose where to save"));
            var destRow = new TableLayoutPanel
            {
                ColumnCount = 3, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
                Margin = new Padding(0, S(6), 0, 0),
            };
            destRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            destBox = new TextBox
            {
                ReadOnly = true, BackColor = Color.White, Dock = DockStyle.Fill, Margin = new Padding(0, S(3), S(8), 0),
                Text = settings.Destination, TabStop = false,
            };
            browseButton = SecondaryButton("Change…", S(96));
            browseButton.Click += (s, e) => ChooseFolder();
            openButton = SecondaryButton("Open", S(72));
            openButton.Margin = new Padding(S(6), 0, 0, 0);
            openButton.Click += (s, e) => OpenFolder(settings.Destination);
            destRow.Controls.Add(destBox, 0, 0);
            destRow.Controls.Add(browseButton, 1, 0);
            destRow.Controls.Add(openButton, 2, 0);
            Add(root, destRow);
            destNote = MakeLabel("", smallFont, TextDim, width, new Padding(0, S(4), 0, S(18)));
            Add(root, destNote);
            UpdateDestinationNote();

            // 3. Options
            Add(root, SectionHeader("3", "Options"));
            var opts = new TableLayoutPanel
            {
                ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
                Margin = new Padding(0, S(6), 0, S(10)),
            };
            opts.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(110)));
            opts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layoutCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = S(330), Margin = new Padding(0, S(2), 0, S(4)) };
            layoutCombo.Items.AddRange(new object[]
            {
                "By month   (2024 \\ 2024-05)",
                "By day   (2024 \\ 2024-05-17)",
                "Same folders as on the iPhone",
                "All in one folder",
            });
            layoutCombo.SelectedIndex = (int)settings.Layout;
            filterCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = S(330), Margin = new Padding(0, S(2), 0, S(4)) };
            filterCombo.Items.AddRange(new object[] { "Photos and videos", "Photos only", "Videos only" });
            filterCombo.SelectedIndex = (int)settings.Filter;
            onlyNewCheck = new CheckBox
            {
                Text = "Only copy new items (skip ones already backed up to this folder)",
                Checked = settings.OnlyNew, AutoSize = true, Margin = new Padding(0, S(6), 0, 0),
            };

            // How much: everything, a percentage (by size), or as much as fits - from the oldest or newest end.
            var howRow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            amountCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = S(210), Margin = new Padding(0, S(2), S(8), S(4)) };
            amountCombo.Items.AddRange(new object[] { "Everything", "A percentage of it", "As much as fits on the drive" });
            amountCombo.SelectedIndex = (int)settings.Amount;
            percentBox = new NumericUpDown
            {
                Minimum = 1, Maximum = 100, Increment = 10, Value = Math.Max(1, Math.Min(100, settings.Percent)),
                Width = S(62), Margin = new Padding(0, S(2), S(4), 0),
            };
            percentLabel = new Label { Text = "% of the total size", AutoSize = true, ForeColor = TextMain, Margin = new Padding(0, S(6), 0, 0) };
            howRow.Controls.Add(amountCombo);
            howRow.Controls.Add(percentBox);
            howRow.Controls.Add(percentLabel);
            tips.SetToolTip(percentBox, "Counted by size: 50% means half of the gigabytes on your iPhone.");
            tips.SetToolTip(amountCombo, "Back up only part of the library when it doesn't all fit. You can back up the rest later; nothing is copied twice.");

            var startRow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 0, 0, S(2)) };
            oldestRadio = new RadioButton { Text = "Oldest first (from the beginning)", AutoSize = true, Checked = !settings.NewestFirst, Margin = new Padding(0, S(4), S(14), 0) };
            newestRadio = new RadioButton { Text = "Newest first (from the end)", AutoSize = true, Checked = settings.NewestFirst, Margin = new Padding(0, S(4), 0, 0) };
            startRow.Controls.Add(oldestRadio);
            startRow.Controls.Add(newestRadio);

            var modeRow = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
                FlowDirection = FlowDirection.TopDown, Margin = new Padding(0, 0, 0, S(2)),
            };
            copyRadio = new RadioButton { Text = "Copy - keep the originals on the iPhone", AutoSize = true, Checked = true, Margin = new Padding(0, S(4), 0, 0) };
            moveRadio = new RadioButton { Text = "Move - delete them from the iPhone after checking each copy", AutoSize = true, Margin = new Padding(0, S(2), 0, 0) };
            modeRow.Controls.Add(copyRadio);
            modeRow.Controls.Add(moveRadio);
            tips.SetToolTip(moveRadio, "Each photo is copied, read back from this PC and compared byte-for-byte with the iPhone's original. " +
                                       "Only then is the original deleted. You'll be asked to confirm first.");
            moveRadio.CheckedChanged += (s, e) =>
            {
                backupButton.Text = MoveMode ? "Move now" : "Back up now";
                moveRadio.ForeColor = MoveMode ? Bad : TextMain;
            };

            layoutCombo.SelectedIndexChanged += (s, e) => SaveOptions();
            filterCombo.SelectedIndexChanged += (s, e) => SaveOptions();
            onlyNewCheck.CheckedChanged += (s, e) => SaveOptions();
            amountCombo.SelectedIndexChanged += (s, e) => { SaveOptions(); UpdateAmountControls(); };
            percentBox.ValueChanged += (s, e) => SaveOptions();
            oldestRadio.CheckedChanged += (s, e) => SaveOptions();
            newestRadio.CheckedChanged += (s, e) => SaveOptions();

            opts.Controls.Add(OptionLabel("Folders"), 0, 0);
            opts.Controls.Add(layoutCombo, 1, 0);
            opts.Controls.Add(OptionLabel("Copy"), 0, 1);
            opts.Controls.Add(filterCombo, 1, 1);
            opts.Controls.Add(OptionLabel("How much"), 0, 2);
            opts.Controls.Add(howRow, 1, 2);
            opts.Controls.Add(OptionLabel("Start from"), 0, 3);
            opts.Controls.Add(startRow, 1, 3);
            opts.Controls.Add(OptionLabel("Mode"), 0, 4);
            opts.Controls.Add(modeRow, 1, 4);
            opts.Controls.Add(onlyNewCheck, 1, 5);
            Add(root, opts);

            // Divider
            Add(root, new Panel { Height = 1, Dock = DockStyle.Fill, BackColor = Line, Margin = new Padding(0, S(6), 0, S(14)) });

            // Status
            statusTitle = MakeLabel("", statusFont, TextMain, width, new Padding(0, 0, 0, S(8)));
            Add(root, statusTitle);
            progressBar = new ProgressBar
            {
                Dock = DockStyle.Fill, Height = S(14), Minimum = 0, Maximum = 1000, Margin = new Padding(0, 0, 0, S(8)),
                MarqueeAnimationSpeed = 30,
            };
            Add(root, progressBar);
            statusDetail = MakeLabel("", baseFont, TextDim, width, new Padding(0));
            statusDetail.MinimumSize = new Size(0, S(64));
            Add(root, statusDetail);

            // Bottom row: links left, buttons right
            var bottom = new TableLayoutPanel
            {
                ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
                Margin = new Padding(0, S(14), 0, 0),
            };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var links = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Left, Margin = new Padding(0), WrapContents = false };
            helpLink = MakeLink("Help & tips");
            helpLink.LinkClicked += (s, e) => ShowHelp();
            logLink = MakeLink("Show details");
            logLink.LinkClicked += (s, e) => OpenLog();
            logLink.Visible = false;
            links.Controls.Add(helpLink);
            links.Controls.Add(logLink);
            var buttons = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Right, Margin = new Padding(0), WrapContents = false,
            };
            backupButton = PrimaryButton("Back up now", S(156));
            backupButton.Click += (s, e) => StartBackup();
            stopButton = SecondaryButton("Stop", S(96));
            stopButton.Height = S(38);
            stopButton.Margin = new Padding(0, 0, S(8), 0);
            stopButton.Click += (s, e) => StopBackup();
            stopButton.Visible = false;
            buttons.Controls.Add(backupButton);
            buttons.Controls.Add(stopButton);
            bottom.Controls.Add(links, 0, 0);
            bottom.Controls.Add(buttons, 1, 0);
            Add(root, bottom);

            Controls.Add(root);
            AcceptButton = backupButton;
        }

        private static void Add(TableLayoutPanel table, Control c)
        {
            table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(c, 0, table.RowCount - 1);
        }

        private Label MakeLabel(string text, Font font, Color color, int maxWidth, Padding margin) => new Label
        {
            Text = text, Font = font, ForeColor = color, AutoSize = true, MaximumSize = new Size(maxWidth, 0),
            Margin = margin, BackColor = Color.Transparent, UseMnemonic = false,
        };

        private Control SectionHeader(string number, string text)
        {
            var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            var badge = new Label
            {
                Text = number, Font = headerFont, ForeColor = Color.White, BackColor = Accent, AutoSize = false,
                Size = new Size(S(22), S(22)), TextAlign = ContentAlignment.MiddleCenter, Margin = new Padding(0, S(1), S(8), 0),
            };
            row.Controls.Add(badge);
            row.Controls.Add(MakeLabel(text, headerFont, TextMain, S(ContentWidth), new Padding(0, S(1), 0, 0)));
            return row;
        }

        private Label OptionLabel(string text) => new Label
        {
            Text = text, AutoSize = true, ForeColor = TextMain, Anchor = AnchorStyles.Left, Margin = new Padding(0, S(5), 0, 0),
        };

        private LinkLabel MakeLink(string text)
        {
            var l = new LinkLabel
            {
                Text = text, AutoSize = true, LinkColor = Accent, ActiveLinkColor = AccentDown, VisitedLinkColor = Accent, UseMnemonic = false,
                LinkBehavior = LinkBehavior.HoverUnderline, Margin = new Padding(0, S(10), S(18), 0),
            };
            return l;
        }

        private Button PrimaryButton(string text, int width)
        {
            var b = new Button
            {
                Text = text, Font = headerFont, FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White,
                Size = new Size(width, S(38)), Margin = new Padding(0), UseVisualStyleBackColor = false, Cursor = Cursors.Hand,
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = AccentHover;
            b.FlatAppearance.MouseDownBackColor = AccentDown;
            b.EnabledChanged += (s, e) =>
            {
                b.BackColor = b.Enabled ? Accent : Disabled;
                b.Cursor = b.Enabled ? Cursors.Hand : Cursors.Default;
            };
            return b;
        }

        private Button SecondaryButton(string text, int width) => new Button
        {
            Text = text, Size = new Size(width, S(30)), Margin = new Padding(0), UseVisualStyleBackColor = true,
        };

        private static Icon LoadAppIcon()
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppIcon.ico"))
            {
                return s == null ? null : new Icon(s);
            }
        }

        // ================================================================== phone detection

        private PhoneInfo SelectedPhone =>
            phones.Count == 0 ? null : phones.Count == 1 ? phones[0] : deviceCombo.SelectedItem as PhoneInfo ?? phones[0];

        private async void Poll()
        {
            if (polling || busy || IsDisposed) return;
            polling = true;
            List<PhoneInfo> found;
            string error = null;
            try
            {
                found = demo
                    ? new List<PhoneInfo> { DemoPhoneSession.Phone }
                    : await deviceThread.Run(WpdPhones.List);
            }
            catch (Exception ex)
            {
                found = new List<PhoneInfo>();
                error = "Windows couldn't list connected devices (" + ex.Message + ").\r\n" +
                        "On a Windows \"N\" edition, install the Media Feature Pack (Settings > Apps > Optional features), then restart.";
            }
            finally
            {
                polling = false;
            }
            if (IsDisposed || busy) return;

            bool changed = error != deviceError || found.Count != phones.Count ||
                           found.Where((p, i) => p.Id != phones[i].Id || p.Name != phones[i].Name).Any();
            if (!changed) return;

            var previous = SelectedPhone?.Id;
            phones = found;
            deviceError = error;
            deviceCombo.BeginUpdate();
            deviceCombo.Items.Clear();
            foreach (var p in phones) deviceCombo.Items.Add(p);
            int keep = phones.FindIndex(p => p.Id == previous);
            if (phones.Count > 0) deviceCombo.SelectedIndex = keep >= 0 ? keep : 0;
            deviceCombo.EndUpdate();
            ShowPhones();
            if (!showingResult) ShowIdleStatus();
            RefreshControls();
        }

        private void ShowPhones()
        {
            if (deviceError != null)
            {
                deviceGlyph.ForeColor = Bad;
                deviceTitle.Text = "Can't look for devices";
                deviceDetail.Text = deviceError;
                deviceCombo.Visible = false;
            }
            else if (phones.Count == 0)
            {
                deviceGlyph.ForeColor = TextDim;
                deviceTitle.Text = "No iPhone connected";
                deviceDetail.Text = "Plug your iPhone into this PC with a USB cable, unlock it, and tap \"Trust\" if it asks.\r\n" +
                                    "Not showing up? Try another cable or USB port, or install the free \"Apple Devices\" app from the Microsoft Store.";
                deviceCombo.Visible = false;
            }
            else
            {
                deviceGlyph.ForeColor = Accent;
                deviceTitle.Text = phones.Count == 1 ? phones[0].Name : phones.Count + " devices connected - pick one:";
                deviceDetail.Text = "Connected. Keep it unlocked until the backup has finished.";
                deviceCombo.Visible = phones.Count > 1;
            }
        }

        // ================================================================== destination & options

        private void ChooseFolder()
        {
            var picked = FolderPicker.Pick(this, "Choose where to save your iPhone photos and videos", settings.Destination);
            if (string.IsNullOrEmpty(picked)) return;
            settings.Destination = picked;
            destBox.Text = picked;
            settings.Save();
            UpdateDestinationNote();
            if (!showingResult) ShowIdleStatus();
            RefreshControls();
        }

        private void UpdateDestinationNote()
        {
            var parts = new List<string>();
            var free = NativeMethods.GetFreeSpace(settings.Destination);
            if (free.HasValue) parts.Add(Naming.FormatBytes(free.Value) + " free on this drive.");
            if (settings.Destination.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0)
                parts.Add("This folder is synced with OneDrive, so the photos will also be uploaded there.");
            destNote.Text = string.Join("  ", parts);
        }

        private void SaveOptions()
        {
            if (layoutCombo.SelectedIndex >= 0) settings.Layout = (FolderLayout)layoutCombo.SelectedIndex;
            if (filterCombo.SelectedIndex >= 0) settings.Filter = (ContentFilter)filterCombo.SelectedIndex;
            settings.OnlyNew = onlyNewCheck.Checked;
            if (amountCombo.SelectedIndex >= 0) settings.Amount = (BackupAmount)amountCombo.SelectedIndex;
            settings.Percent = (int)percentBox.Value;
            settings.NewestFirst = newestRadio.Checked;
            settings.Save();
        }

        private void UpdateAmountControls()
        {
            bool idle = !busy;
            var amount = (BackupAmount)Math.Max(0, amountCombo.SelectedIndex);
            percentBox.Visible = percentLabel.Visible = amount == BackupAmount.Percentage;
            amountCombo.Enabled = idle;
            percentBox.Enabled = idle;
            oldestRadio.Enabled = newestRadio.Enabled = idle && amount != BackupAmount.Everything;
        }

        private void OpenFolder(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't open the folder:\r\n" + ex.Message, AppSettings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // ================================================================== backup

        private async void StartBackup()
        {
            var phone = SelectedPhone;
            if (busy || phone == null) return;
            string dest = settings.Destination;
            SaveOptions();
            bool move = MoveMode;
            if (move && !ConfirmMove(dest)) return;

            busy = true;
            showingResult = false;
            cts = new CancellationTokenSource();
            var token = cts.Token;
            logLink.Visible = false;
            RefreshControls();
            progressBar.Style = ProgressBarStyle.Marquee;
            SetStatus("Connecting to " + phone.Name + "...", "Keep your iPhone unlocked. If it asks \"Trust This Computer?\", tap Trust.", TextMain);

            var options = new BackupOptions
            {
                Destination = dest,
                Layout = settings.Layout,
                Filter = settings.Filter,
                OnlyNew = settings.OnlyNew,
                FreeSpaceProvider = NativeMethods.GetFreeSpace,
                Amount = settings.Amount,
                Percent = settings.Percent,
                NewestFirst = settings.NewestFirst,
                DeleteFromPhone = move,
            };
            runPlan = settings.Amount == BackupAmount.Percentage
                ? $"Backing up the {(settings.NewestFirst ? "newest" : "oldest")} {settings.Percent}% of your library (by size)."
                : settings.Amount == BackupAmount.AsMuchAsFits
                    ? $"Backing up as much as fits, starting with the {(settings.NewestFirst ? "newest" : "oldest")} items."
                    : null;
            if (move) runPlan = (runPlan == null ? "" : runPlan + "\r\n") + "Move: originals are deleted from the iPhone at the end, once every copy has been checked.";
            var progress = new Progress<BackupProgress>(OnProgress);

            BackupResult result = null;
            Exception connectError = null, unexpected = null;
            FileLog log = null;
            try
            {
                log = new FileLog(AppSettings.NewLogPath());
                lastLogPath = log.Path;
                log.Info($"{AppSettings.AppName} {Assembly.GetExecutingAssembly().GetName().Version} on {Environment.OSVersion}");
                var runLog = log;
                result = await deviceThread.Run(() =>
                {
                    using (NativeMethods.PreventSleep())
                    {
                        IDeviceSession session;
                        try
                        {
                            session = demo ? (IDeviceSession)new DemoPhoneSession() : WpdPhoneSession.Open(phone, runLog, allowDelete: move);
                        }
                        catch (Exception ex)
                        {
                            runLog.Error("Couldn't connect to the phone.", ex);
                            throw new ConnectFailedException(ex);
                        }
                        using (session)
                        {
                            return new BackupEngine(runLog).Run(session, options, progress, token);
                        }
                    }
                });
            }
            catch (ConnectFailedException ex)
            {
                connectError = ex.InnerException;
            }
            catch (Exception ex)
            {
                unexpected = ex;
                log?.Error("Unexpected error.", ex);
            }
            finally
            {
                log?.Dispose();
                busy = false;
                cts.Dispose();
                cts = null;
            }

            if (IsDisposed) return;
            ShowResult(phone, dest, result, connectError, unexpected);
            UpdateDestinationNote();
            RefreshControls();
            if (closeWhenStopped) Close();
        }

        private bool ConfirmMove(string dest)
        {
            var answer = MessageBox.Show(this,
                "Move photos and videos off your iPhone?\r\n\r\n" +
                "Pixport will copy them to\r\n" + dest + "\r\n" +
                "read every copy back from this PC and compare it byte-for-byte with the original, and then DELETE the originals from your iPhone.\r\n\r\n" +
                "Please note:\r\n" +
                "- Deleting over USB is permanent. The photos do NOT go to \"Recently Deleted\" on the iPhone.\r\n" +
                "- If iCloud Photos is on, deleting them on the iPhone also removes them from iCloud and your other devices.\r\n" +
                "- Photos already in this backup folder are re-checked against the iPhone and deleted too.\r\n" +
                "- Live Photos and edited photos are only deleted when all their parts were backed up.\r\n" +
                "- If you stop the backup or the cable comes loose, nothing is deleted.\r\n\r\n" +
                "Delete the originals from the iPhone after copying?",
                AppSettings.AppName + " - Move", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            return answer == DialogResult.Yes;
        }

        private void StopBackup()
        {
            if (!busy || cts == null || cts.IsCancellationRequested) return;
            cts.Cancel();
            stopButton.Enabled = false;
            SetStatus("Stopping...", "Finishing the current file. Everything copied so far is kept.", TextMain);
        }

        private void OnProgress(BackupProgress p)
        {
            if (!busy || IsDisposed || (cts != null && cts.IsCancellationRequested) || p.Stage == BackupStage.Finished) return;
            var lines = new List<string>();
            if (runPlan != null) lines.Add(runPlan);

            if (p.Stage == BackupStage.Scanning && p.Processed == 0 && p.AlreadyBackedUp == 0)
            {
                progressBar.Style = ProgressBarStyle.Marquee;
                lines.Add(Naming.Plural(p.Scanned, "file") + " found so far. Copying starts as soon as the first folder has been read.");
                SetStatus("Reading your iPhone...", string.Join("\r\n", lines), TextMain);
                return;
            }

            progressBar.Style = ProgressBarStyle.Continuous;
            if (p.Stage == BackupStage.Deleting)
            {
                progressBar.Value = p.ToDelete > 0 ? Math.Min(1000, p.Deleted * 1000 / p.ToDelete) : 0;
                SetStatus($"Removing copied items from the iPhone: {Math.Min(p.Deleted + 1, p.ToDelete):N0} of {p.ToDelete:N0}",
                          "Every one of these has an identical, checked copy on this PC.\r\nNow removing: " + p.CurrentItem, TextMain);
                return;
            }
            progressBar.Value = Math.Max(0, Math.Min(1000, (int)Math.Round(p.Fraction * 1000)));

            string title;
            string eta = string.Empty;
            if (p.ListingComplete && p.ToCopy > 0)
            {
                title = $"Copying {Math.Min(p.Processed + 1, p.ToCopy):N0} of {p.ToCopy:N0}";
                if (p.CopyElapsed.TotalSeconds > 4 && p.BytesDone > 0 && p.BytesToCopy > p.BytesDone)
                {
                    double rate = p.BytesDone / p.CopyElapsed.TotalSeconds;
                    eta = "  -  about " + Naming.FormatDuration(TimeSpan.FromSeconds((p.BytesToCopy - p.BytesDone) / rate)) + " left";
                }
                lines.Add(Naming.FormatBytes(p.BytesDone) + " of " + Naming.FormatBytes(p.BytesToCopy) + eta);
            }
            else
            {
                title = string.IsNullOrEmpty(p.CurrentItem) ? "Checking what's new..."
                      : p.Copied > 0 ? $"Copying... {p.Copied:N0} copied so far" : "Copying...";
                if (p.CopyElapsed.TotalSeconds > 30 && p.Fraction > 0.03 && p.Fraction < 1)
                {
                    eta = "  -  roughly " + Naming.FormatDuration(TimeSpan.FromSeconds(p.CopyElapsed.TotalSeconds * (1 - p.Fraction) / p.Fraction)) + " left";
                }
                lines.Add((p.BytesCopied > 0 ? Naming.FormatBytes(p.BytesCopied) + " copied" + eta + ". " : "") +
                          (p.ListingComplete
                              ? "The whole iPhone has been read."
                              : "Still reading the iPhone: " + Naming.Plural(p.Scanned, "file") + " found so far (about " +
                                Math.Round(p.ListingFraction * 100) + "% of its folders)."));
            }

            if (!string.IsNullOrEmpty(p.CurrentItem))
            {
                lines.Add((p.CurrentAction == BackupAction.Checking ? "Now checking (already backed up): " : "Now copying: ") + p.CurrentItem +
                          (p.CurrentItemDate.HasValue ? "  (" + p.CurrentItemDate.Value.ToString("MMM yyyy", System.Globalization.CultureInfo.CurrentCulture) + ")" : ""));
            }
            if (p.AlreadyBackedUp > 0)
                lines.Add(Naming.Plural(p.AlreadyBackedUp, "item was", "items were") + " already backed up" +
                          (MoveMode ? " (" + p.Checked.ToString("N0") + " re-checked so far for deleting)." : " (skipped)."));
            if (p.Failed > 0) lines.Add(Naming.Plural(p.Failed, "item") + " couldn't be copied so far.");
            SetStatus(title, string.Join("\r\n", lines), TextMain);
        }

        private void ShowResult(PhoneInfo phone, string dest, BackupResult r, Exception connectError, Exception unexpected)
        {
            showingResult = true;
            progressBar.Style = ProgressBarStyle.Continuous;
            logLink.Visible = lastLogPath != null;

            if (connectError != null)
            {
                progressBar.Value = 0;
                SetStatus("Couldn't connect to " + phone.Name,
                          "Unlock your iPhone (and tap \"Trust\" if it asks), then click Back up now again.\r\n" +
                          "If it keeps happening, unplug the cable and plug it back in.\r\nDetails: " + connectError.Message, Bad);
                SystemSounds.Exclamation.Play();
                return;
            }
            if (unexpected != null || r == null)
            {
                progressBar.Value = 0;
                SetStatus("Something went wrong", (unexpected?.Message ?? "Unknown error.") + "\r\nClick \"Show details\" for more information.", Bad);
                SystemSounds.Exclamation.Play();
                return;
            }

            string copied = Naming.Plural(r.Copied, "new item") + (r.Copied > 0 ? " (" + Naming.FormatBytes(r.BytesCopied) + ")" : "");
            var sel = r.Selection;
            string part = sel == null || sel.Amount == BackupAmount.Everything ? "" : "\r\n" + sel.Describe();
            if (MoveMode)
            {
                part += "\r\nRemoved " + Naming.Plural(r.DeletedFromPhone, "item") + " from the iPhone (each one has a checked copy here).";
                int kept = r.KeptIncompleteGroups + r.KeptNoVerifiedCopy + r.DeleteRefused + r.KeptAfterReadError;
                if (kept > 0)
                {
                    var why = new List<string>();
                    if (r.KeptIncompleteGroups > 0) why.Add(r.KeptIncompleteGroups.ToString("N0") + " because another part of the same Live Photo or edited photo isn't backed up");
                    if (r.KeptNoVerifiedCopy > 0) why.Add(r.KeptNoVerifiedCopy.ToString("N0") + " because their copy here is missing or not identical");
                    if (r.DeleteRefused > 0) why.Add(r.DeleteRefused.ToString("N0") + " because the iPhone refused");
                    if (r.KeptAfterReadError > 0) why.Add(r.KeptAfterReadError.ToString("N0") + " because they were copied after a read error (the next Move re-checks and removes them)");
                    part += "\r\nKept " + Naming.Plural(kept, "item") + " on the iPhone: " + string.Join("; ", why) + ".";
                }
                if (!string.IsNullOrEmpty(r.DeleteMessage)) part += "\r\n" + r.DeleteMessage;
            }
            switch (r.Outcome)
            {
                case BackupOutcome.Completed when r.Failed == 0 && r.Copied == 0:
                    progressBar.Value = 1000;
                    SetStatus(MoveMode && r.DeletedFromPhone > 0 ? "Move complete" : "You're all caught up",
                              "No new photos or videos since your last backup. " +
                              Naming.Plural(r.AlreadyBackedUp, "item is", "items are") + " already safely backed up in\r\n" + dest + part, Good);
                    SystemSounds.Asterisk.Play();
                    break;

                case BackupOutcome.Completed when r.Failed == 0:
                    progressBar.Value = 1000;
                    SetStatus(MoveMode ? "Move complete" : "Backup complete",
                              "Copied " + copied + " to\r\n" + dest +
                              (r.AlreadyBackedUp > 0 ? "\r\n" + Naming.Plural(r.AlreadyBackedUp, "item was", "items were") + " already backed up." : "") + part, Good);
                    SystemSounds.Asterisk.Play();
                    break;

                case BackupOutcome.Completed:
                    progressBar.Value = 1000;
                    SetStatus("Backup finished, but some items were skipped",
                              "Copied " + copied + ". " + Naming.Plural(r.Failed, "item") + " couldn't be copied; click Back up now to try them again.\r\n" +
                              "If you use iCloud Photos with \"Optimize iPhone Storage\", some items may be stored only in iCloud." + part, Warn);
                    SystemSounds.Exclamation.Play();
                    break;

                case BackupOutcome.NothingFound:
                    progressBar.Value = 0;
                    SetStatus("No photos found on " + phone.Name,
                              "Unlock your iPhone and keep it unlocked, tap \"Trust\" if it asks, then click Back up now again.\r\n" +
                              "If that doesn't help, unplug the cable and plug it back in.", Warn);
                    SystemSounds.Exclamation.Play();
                    break;

                case BackupOutcome.Cancelled:
                    SetStatus("Backup stopped",
                              "Copied " + copied + " before stopping. Click Back up now to continue; items already copied are skipped." +
                              (MoveMode ? "\r\nNothing was deleted from the iPhone." : ""), TextMain);
                    break;

                case BackupOutcome.DeviceLost:
                    SetStatus("Lost the connection to your iPhone",
                              (r.Message ?? "") + " Copied " + copied + " before that.\r\n" +
                              "Reconnect and unlock your iPhone, then click Back up now. It continues where it left off." +
                              (MoveMode ? "\r\nNothing was deleted from the iPhone." : ""), Bad);
                    SystemSounds.Exclamation.Play();
                    break;

                case BackupOutcome.NotEnoughSpace:
                    SetStatus(r.Copied > 0 ? "The drive is full" : "Not enough space",
                              (r.Copied > 0 ? "Copied " + copied + " before the drive filled up. " : "") + (r.Message ?? "") + "\r\n" +
                              "To get the rest: free up space or move the backup to an external drive, then click Back up now. " +
                              "It continues where it left off." +
                              (settings.Amount == BackupAmount.Everything
                                  ? "\r\nTip: \"As much as fits on the drive\" (Options > How much) stops at a full drive without this warning."
                                  : "") + (MoveMode ? part : ""), Bad);
                    SystemSounds.Exclamation.Play();
                    break;

                default:
                    progressBar.Value = 0;
                    SetStatus("The backup couldn't run", r.Message ?? "Unknown error.", Bad);
                    SystemSounds.Exclamation.Play();
                    break;
            }
        }

        private void ShowIdleStatus()
        {
            progressBar.Style = ProgressBarStyle.Continuous;
            progressBar.Value = 0;
            if (SelectedPhone == null)
                SetStatus("Waiting for your iPhone...", "As soon as you connect it, it shows up above.", TextDim);
            else
                SetStatus("Ready", "Click Back up now to copy new photos and videos to\r\n" + settings.Destination, TextMain);
        }

        private void SetStatus(string title, string detail, Color titleColor)
        {
            statusTitle.Text = title;
            statusTitle.ForeColor = titleColor;
            statusDetail.Text = detail;
        }

        private void RefreshControls()
        {
            bool idle = !busy;
            backupButton.Enabled = idle && SelectedPhone != null && !string.IsNullOrEmpty(settings.Destination);
            backupButton.BackColor = backupButton.Enabled ? Accent : Disabled;
            stopButton.Visible = busy;
            stopButton.Enabled = busy && cts != null && !cts.IsCancellationRequested;
            browseButton.Enabled = idle;
            deviceCombo.Enabled = idle;
            layoutCombo.Enabled = idle;
            filterCombo.Enabled = idle;
            onlyNewCheck.Enabled = idle;
            copyRadio.Enabled = moveRadio.Enabled = idle;
            UpdateAmountControls();
            if (busy) pollTimer.Stop();
            else if (Visible && !pollTimer.Enabled) pollTimer.Start();
        }

        // ================================================================== misc

        private void OpenLog()
        {
            try
            {
                if (lastLogPath != null && File.Exists(lastLogPath)) Process.Start(lastLogPath);
                else OpenFolder(AppSettings.LogFolder);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't open the log:\r\n" + ex.Message, AppSettings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShowHelp()
        {
            MessageBox.Show(this,
                "Connecting\r\n" +
                "- Use a USB cable that can transfer data, unlock your iPhone and keep it unlocked while backing up.\r\n" +
                "- When your iPhone asks \"Trust This Computer?\", tap Trust and enter your passcode.\r\n" +
                "- iPhone not showing up? Install the free \"Apple Devices\" app from the Microsoft Store (it adds Apple's USB drivers), then unplug and reconnect.\r\n\r\n" +
                "Getting the originals\r\n" +
                "- On the iPhone, open Settings > Apps > Photos (or Settings > Photos on older iOS) and set \"Transfer to Mac or PC\" to \"Keep Originals\". " +
                "This copies photos and videos exactly as they are (HEIC/HEVC) and avoids many transfer errors.\r\n" +
                "- To view HEIC photos on Windows, install \"HEIF Image Extensions\" from the Microsoft Store.\r\n" +
                "- With iCloud Photos and \"Optimize iPhone Storage\" turned on, only items that are stored on the phone itself can be copied.\r\n\r\n" +
                "Not enough space for everything?\r\n" +
                "- Under Options > How much, choose a percentage (by size) or \"As much as fits on the drive\", and whether to start from the oldest or the newest items. " +
                "When it's done, Pixport shows which dates were covered. Later, back up the rest (e.g. the newest items, or Everything) to another drive or after freeing space; nothing is copied twice.\r\n\r\n" +
                "Copy or Move\r\n" +
                "- Copy (default) never changes anything on the iPhone.\r\n" +
                "- Move deletes the originals from the iPhone at the end of the backup, but only for items whose copy on this PC was read back and " +
                "matched the iPhone's original byte-for-byte. Live Photos and edited photos are only deleted when all their parts are backed up. " +
                "Deleting over USB is permanent (no \"Recently Deleted\"), and with iCloud Photos on it also removes the photo from iCloud. " +
                "Move is never remembered: the app always starts in Copy mode.\r\n\r\n" +
                "How backups work\r\n" +
                "- Pixport reads the iPhone one folder at a time and copies each folder right away, so copying starts within seconds.\r\n" +
                "- Each backup only copies what's new. Already-copied items are remembered in a hidden \".pixport\" folder inside your backup folder.\r\n" +
                "- You can stop at any time; next time it continues where it left off.\r\n" +
                "- Photos are sorted by the date they were taken. Nothing on your iPhone is changed or deleted.",
                "Help & tips", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy)
            {
                e.Cancel = true;
                if (closeWhenStopped) return;
                var answer = MessageBox.Show(this,
                    "A backup is still running.\r\n\r\nStop it and close? Everything copied so far is kept, and next time it continues where it left off.",
                    AppSettings.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes) return;
                closeWhenStopped = true;
                StopBackup();
                // If the phone stops responding mid-file, don't keep the user waiting forever.
                var giveUp = new System.Windows.Forms.Timer { Interval = 120000 }; // a large video can take a while to finish
                giveUp.Tick += (s, a) => { giveUp.Stop(); Environment.Exit(0); };
                giveUp.Start();
                return;
            }
            pollTimer.Stop();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            deviceThread.Dispose();
            base.OnFormClosed(e);
        }

        private sealed class ConnectFailedException : Exception
        {
            public ConnectFailedException(Exception inner) : base(inner.Message, inner) { }
        }
    }
}
