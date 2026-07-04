using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace KeypressDisabler
{
    public sealed class MainForm : Form
    {
        DataGridView dgvKeyboards;
        DataGridViewTextBoxColumn colName;
        DataGridViewTextBoxColumn colStatus;
        DataGridViewButtonColumn colToggle;
        Button btnRefresh;
        Button btnDisableAll;
        Button btnEnableAll;
        CheckBox chkStartup;
        Label lblStatus;
        NotifyIcon notifyIcon;
        ContextMenuStrip trayMenu;

        List<KeyboardDevice> _keyboards = new List<KeyboardDevice>();
        bool _exitRequested;

        // ── Raw Input registration ─────────────────────────────────────────────
        const uint WM_INPUT          = 0x00FF;
        const uint RIDEV_INPUTSINK   = 0x00000100;

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint   dwFlags;
            public IntPtr hwndTarget;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterRawInputDevices(
            [MarshalAs(UnmanagedType.LPArray)] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices, uint cbSize);

        // ─────────────────────────────────────────────────────────────────────

        public MainForm()
        {
            BuildControls();
            SetupTrayIcon();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterKeyboardRawInput();
            LoadKeyboards();
            LoadStartupSetting();
        }

        void RegisterKeyboardRawInput()
        {
            // RIDEV_INPUTSINK: receive WM_INPUT even when this window is not in focus —
            // required so we can identify (and replay) keystrokes while blocking is active.
            // Usage page 0x01 / usage 0x06 = generic keyboard.
            var rid = new RAWINPUTDEVICE
            {
                usUsagePage = 0x01,
                usUsage     = 0x06,
                dwFlags     = RIDEV_INPUTSINK,
                hwndTarget  = Handle
            };
            RegisterRawInputDevices(new[] { rid }, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
        }

        // Every keystroke (with its source device) arrives here as WM_INPUT. While
        // blocking is active the low-level hook has already dropped the real key;
        // ProcessRawInput replays it if it came from an allowed keyboard.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)WM_INPUT)
                InputBlocker.ProcessRawInput(m.LParam);
            base.WndProc(ref m);
        }

        // ── Build UI ──────────────────────────────────────────────────────────

        void BuildControls()
        {
            Text = "Keypress Disabler";
            Size = new Size(580, 460);
            MinimumSize = new Size(460, 380);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;

            var pnlHeader = new Panel { Dock = DockStyle.Top, Height = 62, BackColor = Color.FromArgb(37, 99, 235) };
            pnlHeader.Controls.Add(new Label
            {
                Text = "Keypress Disabler", ForeColor = Color.White,
                Font = new Font("Segoe UI", 14, FontStyle.Bold), Location = new Point(14, 8), AutoSize = true
            });
            pnlHeader.Controls.Add(new Label
            {
                Text = "Block keyboard input per device — works immediately, no driver changes needed",
                ForeColor = Color.FromArgb(190, 215, 255), Font = new Font("Segoe UI", 8.5f),
                Location = new Point(16, 36), AutoSize = true
            });

            var pnlBottom = new Panel { Dock = DockStyle.Bottom, Height = 98, BackColor = Color.FromArgb(248, 249, 250) };
            pnlBottom.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Color.FromArgb(220, 220, 220) });

            btnRefresh    = MakeBtn("Refresh",      12,  16,  88,  SystemColors.Control, SystemColors.ControlText);
            btnDisableAll = MakeBtn("Disable All", 114,  16, 110, Color.FromArgb(220, 53, 69),  Color.White);
            btnEnableAll  = MakeBtn("Enable All",  238,  16, 110, Color.FromArgb(25, 135, 84),  Color.White);

            btnRefresh.Click    += (s, e) => LoadKeyboards();
            btnDisableAll.Click += BtnDisableAll_Click;
            btnEnableAll.Click  += BtnEnableAll_Click;

            chkStartup = new CheckBox
            {
                Text = "Start automatically with Windows (runs as Administrator)",
                Font = new Font("Segoe UI", 9), Location = new Point(13, 56), AutoSize = true
            };
            chkStartup.CheckedChanged += ChkStartup_CheckedChanged;

            lblStatus = new Label
            {
                Text = "Loading…", ForeColor = Color.Gray,
                Font = new Font("Segoe UI", 8), Location = new Point(365, 20), AutoSize = true
            };

            pnlBottom.Controls.Add(btnRefresh);
            pnlBottom.Controls.Add(btnDisableAll);
            pnlBottom.Controls.Add(btnEnableAll);
            pnlBottom.Controls.Add(chkStartup);
            pnlBottom.Controls.Add(lblStatus);

            colName   = new DataGridViewTextBoxColumn { Name = "colName",   HeaderText = "Keyboard Device", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable };
            colStatus = new DataGridViewTextBoxColumn { Name = "colStatus", HeaderText = "Status",          Width = 110, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable };
            colToggle = new DataGridViewButtonColumn  { Name = "colToggle", HeaderText = "Action",          Width = 85,  SortMode = DataGridViewColumnSortMode.NotSortable, UseColumnTextForButtonValue = false };

            dgvKeyboards = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                ReadOnly = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false, RowHeadersVisible = false, BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None, GridColor = Color.FromArgb(230, 232, 235),
                Font = new Font("Segoe UI", 9), CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal
            };
            dgvKeyboards.RowTemplate.Height = 38;
            dgvKeyboards.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(243, 244, 246);
            dgvKeyboards.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9, FontStyle.Bold);
            dgvKeyboards.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(55, 65, 81);
            dgvKeyboards.EnableHeadersVisualStyles = false;
            dgvKeyboards.ColumnHeadersHeight = 34;
            dgvKeyboards.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            dgvKeyboards.Columns.AddRange(new DataGridViewColumn[] { colName, colStatus, colToggle });
            dgvKeyboards.CellContentClick += DgvKeyboards_CellContentClick;

            Controls.Add(dgvKeyboards);
            Controls.Add(pnlBottom);
            Controls.Add(pnlHeader);
        }

        static Button MakeBtn(string text, int x, int y, int w, Color back, Color fore)
        {
            var b = new Button
            {
                Text = text, Location = new Point(x, y), Size = new Size(w, 30),
                FlatStyle = FlatStyle.Flat, BackColor = back, ForeColor = fore,
                Font = new Font("Segoe UI", 9), Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        // ── Tray ──────────────────────────────────────────────────────────────

        void SetupTrayIcon()
        {
            trayMenu = new ContextMenuStrip();
            var miOpen    = new ToolStripMenuItem("Open Keypress Disabler");
            var miDisable = new ToolStripMenuItem("Block All Keyboards");
            var miEnable  = new ToolStripMenuItem("Unblock All Keyboards");
            var miExit    = new ToolStripMenuItem("Exit");

            miOpen.Font      = new Font(miOpen.Font, FontStyle.Bold);
            miOpen.Click    += (s, e) => RestoreWindow();
            miDisable.Click += BtnDisableAll_Click;
            miEnable.Click  += BtnEnableAll_Click;
            miExit.Click    += (s, e) => { _exitRequested = true; Application.Exit(); };

            trayMenu.Items.Add(miOpen);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(miDisable);
            trayMenu.Items.Add(miEnable);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(miExit);

            notifyIcon = new NotifyIcon
            {
                Text = "Keypress Disabler",
                Icon = BuildTrayIcon(false),
                ContextMenuStrip = trayMenu,
                Visible = true
            };
            notifyIcon.DoubleClick += (s, e) => RestoreWindow();
        }

        void RestoreWindow() { Show(); WindowState = FormWindowState.Normal; Activate(); }

        // ── Device list ───────────────────────────────────────────────────────

        void LoadKeyboards()
        {
            try
            {
                _keyboards = DeviceManager.GetKeyboards();
                RebuildGrid();
                SetStatus(string.Format("Found {0} keyboard device(s).", _keyboards.Count));
            }
            catch (Exception ex) { SetStatus("Error: " + ex.Message); }
        }

        void RebuildGrid()
        {
            dgvKeyboards.Rows.Clear();
            foreach (KeyboardDevice kb in _keyboards)
            {
                bool blocked = InputBlocker.IsBlocked(kb.RawInputHandle) || !kb.IsDriverEnabled;

                string label = string.IsNullOrEmpty(kb.ConnectionType)
                    ? kb.Name
                    : string.Format("{0}  [{1}]", kb.Name, kb.ConnectionType);

                string statusText = blocked ? "● Blocked" : "○ Active";

                int idx = dgvKeyboards.Rows.Add(label, statusText, blocked ? "Unblock" : "Block");
                var row = dgvKeyboards.Rows[idx];
                row.Tag = kb;
                row.Cells[0].ToolTipText = kb.InstanceId;
                ApplyRowStyle(row, !blocked);
            }
            UpdateTrayState();
        }

        static void ApplyRowStyle(DataGridViewRow row, bool active)
        {
            row.Cells[1].Style.ForeColor = active ? Color.FromArgb(21, 128, 61) : Color.FromArgb(220, 53, 69);
            row.DefaultCellStyle.ForeColor = active ? Color.FromArgb(17, 24, 39) : Color.FromArgb(107, 114, 128);
        }

        // ── Per-device toggle ─────────────────────────────────────────────────

        void DgvKeyboards_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.ColumnIndex != colToggle.Index || e.RowIndex < 0) return;
            dgvKeyboards.CommitEdit(DataGridViewDataErrorContexts.Commit);
            var kb = (KeyboardDevice)dgvKeyboards.Rows[e.RowIndex].Tag;
            ToggleDevice(kb);
        }

        void ToggleDevice(KeyboardDevice kb)
        {
            if (kb.RawInputHandle == IntPtr.Zero)
            {
                ShowError(string.Format(
                    "Could not map \"{0}\" to a Raw Input device handle.\n\n" +
                    "Try clicking Refresh — if the keyboard was just connected it may not be registered yet.",
                    kb.Name));
                return;
            }

            bool wantBlocked = !InputBlocker.IsBlocked(kb.RawInputHandle);
            InputBlocker.SetBlocked(kb.RawInputHandle, wantBlocked);
            RebuildGrid();
            SetStatus(string.Format("{0}: {1}.", kb.Name, wantBlocked ? "input blocked" : "input allowed"));
        }

        // ── Block All / Unblock All ───────────────────────────────────────────

        void BtnDisableAll_Click(object sender, EventArgs e)
        {
            var answer = MessageBox.Show(
                "This will block ALL keyboard input immediately.\n\n" +
                "Use the system tray icon (right-click → Unblock All Keyboards) to restore input " +
                "using only your mouse.\n\nContinue?",
                "Block All Keyboards", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;

            InputBlocker.BlockAll();
            RebuildGrid();
            SetStatus("All keyboard input is now blocked.");
        }

        void BtnEnableAll_Click(object sender, EventArgs e)
        {
            InputBlocker.UnblockAll();
            RebuildGrid();
            SetStatus("All keyboards unblocked.");
        }

        // ── Startup ───────────────────────────────────────────────────────────

        void LoadStartupSetting()
        {
            chkStartup.CheckedChanged -= ChkStartup_CheckedChanged;
            chkStartup.Checked = StartupManager.IsEnabled();
            chkStartup.CheckedChanged += ChkStartup_CheckedChanged;
        }

        void ChkStartup_CheckedChanged(object sender, EventArgs e)
        {
            bool want = chkStartup.Checked;
            if (!StartupManager.SetEnabled(want))
            {
                chkStartup.CheckedChanged -= ChkStartup_CheckedChanged;
                chkStartup.Checked = !want;
                chkStartup.CheckedChanged += ChkStartup_CheckedChanged;
                ShowError("Failed to update startup setting.");
                return;
            }
            SetStatus(want ? "App will start automatically with Windows." : "Auto-start disabled.");
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        void SetStatus(string msg) { if (lblStatus != null) lblStatus.Text = msg; }

        static void ShowError(string msg) =>
            MessageBox.Show(msg, "Keypress Disabler", MessageBoxButtons.OK, MessageBoxIcon.Error);

        void UpdateTrayState()
        {
            bool anyBlocked = InputBlocker.AnyBlocked;
            notifyIcon.Icon = BuildTrayIcon(anyBlocked);
            notifyIcon.Text = anyBlocked
                ? "Keypress Disabler — keyboard input blocked"
                : "Keypress Disabler — all keyboards active";
        }

        static Icon BuildTrayIcon(bool blocked)
        {
            using (var bmp = new Bitmap(16, 16))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                var fill = blocked ? Color.FromArgb(220, 53, 69) : Color.FromArgb(25, 135, 84);
                using (var fb = new SolidBrush(fill)) g.FillRectangle(fb, 1, 4, 14, 9);
                using (var p  = new Pen(Color.FromArgb(60, 60, 60))) g.DrawRectangle(p, 1, 4, 14, 9);
                using (var kb = new SolidBrush(Color.White))
                    for (int r = 0; r < 2; r++)
                        for (int c = 0; c < 5; c++)
                            g.FillRectangle(kb, 2 + c * 3, 6 + r * 3, 2, 2);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        // ── Window lifecycle ──────────────────────────────────────────────────

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) Hide();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_exitRequested && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                notifyIcon.ShowBalloonTip(2500, "Keypress Disabler",
                    "Still running in the system tray. Keyboard blocks remain active.",
                    ToolTipIcon.Info);
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                InputBlocker.Dispose();
                notifyIcon?.Dispose();
                trayMenu?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
