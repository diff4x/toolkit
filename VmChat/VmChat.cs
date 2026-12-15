using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VmChatApp
{
    public enum AppRole
    {
        None = 0,
        Host = 1,
        Vm = 2
    }

    public class SmoothFlowPanel : FlowLayoutPanel
    {
        public SmoothFlowPanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
        }
    }

    public class FileBubbleHandle
    {
        public Label StatusLabel;
        public ProgressBar ProgressBar;
        public LinkLabel ActionLink;
        public string TempPath;
        public string FileName;
        public long FileSize;
    }

    public class ChatForm : Form
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private const byte TYPE_TEXT = 1;
        private const byte TYPE_IMAGE = 2;
        private const byte TYPE_FILE = 3;

        private const int MAX_TEXT_BYTES = 2 * 1024 * 1024;           // 2 MB
        private const int MAX_IMAGE_BYTES = 20 * 1024 * 1024;         // 20 MB
        private const long MAX_FILE_BYTES = 1024L * 1024 * 1024;      // 1 GB
        private const long DRAG_IMAGE_PREVIEW_LIMIT = 10L * 1024 * 1024; // 10 MB
        private const int MAX_FILENAME_BYTES = 1024;
        private const int STREAM_CHUNK_SIZE = 64 * 1024;              // 64 KB

        private const string FW_RULE_NAME = "Allow-Host-VmChat";
        private const string FW_REMOTE_SUBNET = "172.16.0.0/12";

        private static readonly string[] RESERVED_WIN_NAMES = new string[]
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private readonly float _dpi;
        private readonly Font _fontHero;
        private readonly Font _fontCardTitle;
        private readonly Font _fontMain;
        private readonly Font _fontBold;
        private readonly Font _fontSmall;
        private readonly string _tempRecvDir;

        // 两套顶层视图：角色选择页 / 聊天主界面
        private Panel rolePanel;
        private Panel roleCenterBox;
        private Panel cardHost;
        private Panel cardVm;
        private Label lblHostBadge;
        private Label lblVmBadge;
        private Label lblRoleDetectHint;

        private Panel mainPanel;
        private FlowLayoutPanel topBar;
        private Label lblRoleBadge;

        // 宿主机专属控件
        private Label lblIp;
        private Panel ipWrap;
        private TextBox txtIp;
        private Button btnFindIp;
        private Button btnConnect;

        // 虚拟机专属控件
        private Label lblVmIpInfo;
        private Button btnCopyVmIp;
        private Button btnFirewall;
        private Button btnListen;

        // 共用控件
        private Label lblPort;
        private Panel portWrap;
        private TextBox txtPort;
        private Button btnStop;
        private Button btnClear;
        private Button btnSwitchRole;
        private Label lblStatus;
        private SmoothFlowPanel chatPanel;
        private TextBox txtInput;
        private Button btnSend;
        private Button btnImgClip;
        private Button btnImgFile;
        private Button btnSendFile;
        private ToolTip toolTip;

        private readonly object _stateLock = new object();
        private readonly object _sendLock = new object();
        private readonly object _tempLock = new object();
        private readonly List<Bitmap> _ownedBitmaps = new List<Bitmap>();
        private readonly List<string> _tempFiles = new List<string>();

        private AppRole _role = AppRole.None;
        private string _localVmIp = null;
        private volatile bool _running = false;
        private TcpListener _listener;
        private TcpClient _client;
        private NetworkStream _stream;

        public ChatForm(string[] args)
        {
            _dpi = DetectDpiScale();
            _fontHero = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold);
            _fontCardTitle = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold);
            _fontMain = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular);
            _fontBold = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            _fontSmall = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _tempRecvDir = Path.Combine(Path.GetTempPath(), "VmChat_Recv");

            AutoScaleMode = AutoScaleMode.None;
            Text = "VmChat - 选择运行角色";
            Size = new Size(S(940), S(760));
            MinimumSize = new Size(S(740), S(560));
            StartPosition = FormStartPosition.CenterScreen;
            Font = _fontMain;
            BackColor = Color.FromArgb(243, 245, 248);
            AllowDrop = true;

            BuildUi();
            BindEvents();
            ApplyArgsOrStartPicker(args);
        }

        private static float DetectDpiScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    if (g.DpiX > 0) return Math.Max(1.0f, g.DpiX / 96.0f);
                }
            }
            catch { }
            return 1.0f;
        }

        private int S(int px)
        {
            return (int)Math.Round(px * _dpi);
        }

        private Panel CreateInputBox(string defaultText, int widthPx, int heightPx, out TextBox inner)
        {
            Panel wrap = new Panel();
            wrap.Size = new Size(S(widthPx), S(heightPx));
            wrap.BackColor = Color.White;
            wrap.Padding = new Padding(S(10), S(4), S(10), S(4));
            wrap.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Color.FromArgb(204, 212, 222)))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, wrap.Width - 1, wrap.Height - 1);
                }
            };

            TextBox tb = new TextBox();
            tb.Text = defaultText;
            tb.Font = _fontMain;
            tb.BorderStyle = BorderStyle.None;
            tb.BackColor = Color.White;
            tb.ForeColor = Color.FromArgb(30, 35, 42);
            tb.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            tb.Width = wrap.ClientSize.Width - S(20);
            tb.Location = new Point(S(10), Math.Max(S(2), (wrap.Height - tb.PreferredHeight) / 2));

            wrap.Resize += delegate
            {
                tb.Width = Math.Max(S(20), wrap.ClientSize.Width - S(20));
                tb.Top = Math.Max(S(2), (wrap.Height - tb.PreferredHeight) / 2);
            };

            wrap.Controls.Add(tb);
            inner = tb;
            return wrap;
        }

        private Button CreateFlatButton(string text, int minWidthPx, int heightPx, Color bg, Color fg, Color border, Color hoverBg)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Font = _fontMain;
            btn.Height = S(heightPx);
            btn.AutoSize = true;
            btn.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            btn.MinimumSize = new Size(S(minWidthPx), S(heightPx));
            btn.Padding = new Padding(S(12), 0, S(12), 0);
            btn.BackColor = bg;
            btn.ForeColor = fg;
            btn.FlatStyle = FlatStyle.Flat;
            if (border == Color.Transparent)
            {
                btn.FlatAppearance.BorderSize = 0;
            }
            else
            {
                btn.FlatAppearance.BorderSize = 1;
                btn.FlatAppearance.BorderColor = border;
            }
            btn.FlatAppearance.MouseOverBackColor = hoverBg;
            btn.Cursor = Cursors.Hand;
            btn.UseVisualStyleBackColor = false;
            return btn;
        }

        private Panel CreateRoleCard(
            string title,
            string subtitle,
            string bullets,
            string actionText,
            Color accentColor,
            Color hoverBg,
            out Label badgeLabel,
            EventHandler onClick)
        {
            Panel card = new Panel();
            card.Size = new Size(S(360), S(286));
            card.BackColor = Color.White;
            card.Cursor = Cursors.Hand;

            bool hovered = false;
            Color defaultBorder = Color.FromArgb(214, 220, 228);

            card.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (SolidBrush bar = new SolidBrush(accentColor))
                {
                    e.Graphics.FillRectangle(bar, 0, 0, card.Width, S(5));
                }
                using (Pen pen = new Pen(hovered ? accentColor : defaultBorder, hovered ? 2 : 1))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                }
            };

            Label lblBadge = new Label();
            lblBadge.Text = "";
            lblBadge.Font = _fontSmall;
            lblBadge.ForeColor = accentColor;
            lblBadge.BackColor = Color.FromArgb(238, 245, 255);
            lblBadge.AutoSize = true;
            lblBadge.Padding = new Padding(S(8), S(3), S(8), S(3));
            lblBadge.Location = new Point(S(24), S(20));
            lblBadge.Visible = false;
            badgeLabel = lblBadge;

            Label lblTitle = new Label();
            lblTitle.Text = title;
            lblTitle.Font = _fontCardTitle;
            lblTitle.ForeColor = Color.FromArgb(24, 30, 38);
            lblTitle.AutoSize = true;
            lblTitle.Location = new Point(S(24), S(54));

            Label lblSub = new Label();
            lblSub.Text = subtitle;
            lblSub.Font = _fontBold;
            lblSub.ForeColor = accentColor;
            lblSub.AutoSize = true;
            lblSub.Location = new Point(S(24), S(86));

            Label lblDesc = new Label();
            lblDesc.Text = bullets;
            lblDesc.Font = _fontSmall;
            lblDesc.ForeColor = Color.FromArgb(88, 98, 112);
            lblDesc.Location = new Point(S(24), S(122));
            lblDesc.Size = new Size(S(312), S(100));

            Label lblBtn = new Label();
            lblBtn.Text = actionText;
            lblBtn.Font = _fontBold;
            lblBtn.ForeColor = Color.White;
            lblBtn.BackColor = accentColor;
            lblBtn.TextAlign = ContentAlignment.MiddleCenter;
            lblBtn.Location = new Point(S(24), S(226));
            lblBtn.Size = new Size(S(312), S(38));

            card.Controls.Add(lblBadge);
            card.Controls.Add(lblTitle);
            card.Controls.Add(lblSub);
            card.Controls.Add(lblDesc);
            card.Controls.Add(lblBtn);

            EventHandler enterHandler = delegate
            {
                if (!hovered)
                {
                    hovered = true;
                    card.BackColor = hoverBg;
                    card.Invalidate();
                }
            };

            EventHandler leaveHandler = delegate
            {
                Point pt = card.PointToClient(Cursor.Position);
                if (!card.ClientRectangle.Contains(pt))
                {
                    hovered = false;
                    card.BackColor = Color.White;
                    card.Invalidate();
                }
            };

            card.Click += onClick;
            card.MouseEnter += enterHandler;
            card.MouseLeave += leaveHandler;

            for (int i = 0; i < card.Controls.Count; i++)
            {
                Control child = card.Controls[i];
                child.Cursor = Cursors.Hand;
                child.Click += onClick;
                child.MouseEnter += enterHandler;
                child.MouseLeave += leaveHandler;
            }

            return card;
        }

        private void BuildUi()
        {
            toolTip = new ToolTip();

            Color colBorder = Color.FromArgb(214, 220, 228);
            Color colPrimary = Color.FromArgb(0, 114, 206);
            Color colPrimaryHover = Color.FromArgb(0, 96, 178);
            Color colTeal = Color.FromArgb(16, 124, 108);
            Color colTealHover = Color.FromArgb(12, 102, 88);
            Color colSecBg = Color.FromArgb(247, 249, 252);
            Color colSecHover = Color.FromArgb(232, 238, 246);
            Color colSecFg = Color.FromArgb(36, 44, 54);
            Color colDangerBg = Color.FromArgb(254, 242, 242);
            Color colDangerBorder = Color.FromArgb(240, 180, 180);
            Color colDangerFg = Color.FromArgb(185, 40, 40);
            Color colDangerHover = Color.FromArgb(252, 226, 226);

            // ==================== A. 启动角色选择页 ====================
            rolePanel = new Panel();
            rolePanel.Dock = DockStyle.Fill;
            rolePanel.BackColor = Color.FromArgb(243, 245, 248);

            roleCenterBox = new Panel();
            roleCenterBox.Size = new Size(S(748), S(420));
            roleCenterBox.BackColor = Color.Transparent;

            Label lblHero = new Label();
            lblHero.Text = "请选择本机在通信中的角色";
            lblHero.Font = _fontHero;
            lblHero.ForeColor = Color.FromArgb(24, 30, 38);
            lblHero.TextAlign = ContentAlignment.MiddleCenter;
            lblHero.Location = new Point(0, S(6));
            lblHero.Size = new Size(S(748), S(38));

            lblRoleDetectHint = new Label();
            lblRoleDetectHint.Text = "正在检测本机网络环境...  选定角色后，界面将只显示当前角色所需的控制项";
            lblRoleDetectHint.Font = _fontSmall;
            lblRoleDetectHint.ForeColor = Color.FromArgb(100, 110, 124);
            lblRoleDetectHint.TextAlign = ContentAlignment.MiddleCenter;
            lblRoleDetectHint.Location = new Point(0, S(50));
            lblRoleDetectHint.Size = new Size(S(748), S(26));

            cardHost = CreateRoleCard(
                "我是宿主机",
                "主动连接端  ·  零入站端口开放",
                "• 主动向虚拟机发起单条双向连接，不破坏宿主机防火墙隔离\r\n" +
                "• 自动查找 Hyper-V 虚拟机 IP，免手查网段\r\n" +
                "• 建链后双方实时互发文本、截图与文件（单文件最大 1 GB）",
                "进入宿主机模式  →",
                colPrimary,
                Color.FromArgb(247, 251, 255),
                out lblHostBadge,
                delegate { SelectRole(AppRole.Host, false); });
            cardHost.Location = new Point(0, S(100));

            cardVm = CreateRoleCard(
                "我是虚拟机 (VM)",
                "被动监听端  ·  仅放行私网段",
                "• 在沙盒虚拟机内监听端口，等待宿主机主动连入\r\n" +
                "• 界面内置一键放行 172.16.0.0/12 私网端口\r\n" +
                "• 收到文件暂存隔离临时区，手动点“另存为”才落盘",
                "进入虚拟机模式  →",
                colTeal,
                Color.FromArgb(244, 252, 250),
                out lblVmBadge,
                delegate { SelectRole(AppRole.Vm, false); });
            cardVm.Location = new Point(S(388), S(100));

            roleCenterBox.Controls.Add(lblHero);
            roleCenterBox.Controls.Add(lblRoleDetectHint);
            roleCenterBox.Controls.Add(cardHost);
            roleCenterBox.Controls.Add(cardVm);

            rolePanel.Controls.Add(roleCenterBox);
            rolePanel.Resize += delegate { CenterRolePicker(); };

            // ==================== B. 聊天主界面 ====================
            mainPanel = new Panel();
            mainPanel.Dock = DockStyle.Fill;
            mainPanel.Visible = false;

            // 1. 顶部工具栏（按角色显隐）
            topBar = new FlowLayoutPanel();
            topBar.Dock = DockStyle.Top;
            topBar.AutoSize = true;
            topBar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            topBar.Padding = new Padding(S(16), S(12), S(16), S(12));
            topBar.BackColor = Color.White;
            topBar.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(colBorder))
                {
                    e.Graphics.DrawLine(pen, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
                }
            };

            lblRoleBadge = new Label();
            lblRoleBadge.Text = "宿主机";
            lblRoleBadge.Font = _fontBold;
            lblRoleBadge.ForeColor = Color.White;
            lblRoleBadge.BackColor = colPrimary;
            lblRoleBadge.AutoSize = false;
            lblRoleBadge.Size = new Size(S(74), S(36));
            lblRoleBadge.TextAlign = ContentAlignment.MiddleCenter;
            lblRoleBadge.Margin = new Padding(0, S(2), S(14), S(4));

            // -- 宿主机专属 --
            lblIp = new Label();
            lblIp.Text = "目标 VM IP";
            lblIp.Font = _fontBold;
            lblIp.ForeColor = Color.FromArgb(72, 82, 96);
            lblIp.AutoSize = true;
            lblIp.Margin = new Padding(0, S(9), S(6), S(4));

            ipWrap = CreateInputBox("", 154, 36, out txtIp);
            ipWrap.Margin = new Padding(0, S(2), S(6), S(4));

            btnFindIp = CreateFlatButton("自动查 IP", 88, 36, colSecBg, colSecFg, colBorder, colSecHover);
            btnFindIp.Margin = new Padding(0, S(2), S(14), S(4));
            toolTip.SetToolTip(btnFindIp, "从 Hyper-V Default Switch 自动获取正在运行的虚拟机 IP");

            // -- 虚拟机专属 --
            lblVmIpInfo = new Label();
            lblVmIpInfo.Text = "本机 IP: 检测中...";
            lblVmIpInfo.Font = _fontBold;
            lblVmIpInfo.ForeColor = Color.FromArgb(36, 44, 54);
            lblVmIpInfo.BackColor = Color.FromArgb(242, 246, 250);
            lblVmIpInfo.AutoSize = true;
            lblVmIpInfo.Padding = new Padding(S(10), S(8), S(10), S(8));
            lblVmIpInfo.Margin = new Padding(0, S(2), S(6), S(4));

            btnCopyVmIp = CreateFlatButton("复制 IP", 76, 36, colSecBg, colSecFg, colBorder, colSecHover);
            btnCopyVmIp.Margin = new Padding(0, S(2), S(14), S(4));
            toolTip.SetToolTip(btnCopyVmIp, "复制虚拟机当前私网 IP，供宿主机端填入连接");

            // -- 共用端口 --
            lblPort = new Label();
            lblPort.Text = "端口";
            lblPort.Font = _fontBold;
            lblPort.ForeColor = Color.FromArgb(72, 82, 96);
            lblPort.AutoSize = true;
            lblPort.Margin = new Padding(0, S(9), S(6), S(4));

            portWrap = CreateInputBox("8899", 76, 36, out txtPort);
            portWrap.Margin = new Padding(0, S(2), S(14), S(4));

            // -- 宿主机主按钮 --
            btnConnect = CreateFlatButton("连接虚拟机", 110, 36, colPrimary, Color.White, Color.Transparent, colPrimaryHover);
            btnConnect.Font = _fontBold;
            btnConnect.Margin = new Padding(0, S(2), S(8), S(4));
            toolTip.SetToolTip(btnConnect, "主动连接虚拟机（宿主机不监听、不开放任何入站端口）");

            // -- 虚拟机专属按钮 --
            btnFirewall = CreateFlatButton("放行私网端口", 118, 36, colSecBg, colSecFg, colBorder, colSecHover);
            btnFirewall.Margin = new Padding(0, S(2), S(8), S(4));
            toolTip.SetToolTip(btnFirewall, "通过 UAC 添加入站规则，仅允许 172.16.0.0/12 私网访问当前端口");

            btnListen = CreateFlatButton("开始监听", 100, 36, colTeal, Color.White, Color.Transparent, colTealHover);
            btnListen.Font = _fontBold;
            btnListen.Margin = new Padding(0, S(2), S(8), S(4));
            toolTip.SetToolTip(btnListen, "开始监听端口并等待宿主机连入，若端口未放行会自动提示放行");

            // -- 共用操作按钮 --
            btnStop = CreateFlatButton("断开", 70, 36, colDangerBg, colDangerFg, colDangerBorder, colDangerHover);
            btnStop.Enabled = false;
            btnStop.Margin = new Padding(0, S(2), S(8), S(4));

            btnClear = CreateFlatButton("清屏", 66, 36, colSecBg, colSecFg, colBorder, colSecHover);
            btnClear.Margin = new Padding(0, S(2), S(8), S(4));

            btnSwitchRole = CreateFlatButton("切换角色", 88, 36, colSecBg, colSecFg, colBorder, colSecHover);
            btnSwitchRole.Margin = new Padding(0, S(2), 0, S(4));
            toolTip.SetToolTip(btnSwitchRole, "断开当前连接并返回角色选择页");

            topBar.Controls.Add(lblRoleBadge);
            topBar.Controls.Add(lblIp);
            topBar.Controls.Add(ipWrap);
            topBar.Controls.Add(btnFindIp);
            topBar.Controls.Add(lblVmIpInfo);
            topBar.Controls.Add(btnCopyVmIp);
            topBar.Controls.Add(lblPort);
            topBar.Controls.Add(portWrap);
            topBar.Controls.Add(btnConnect);
            topBar.Controls.Add(btnFirewall);
            topBar.Controls.Add(btnListen);
            topBar.Controls.Add(btnStop);
            topBar.Controls.Add(btnClear);
            topBar.Controls.Add(btnSwitchRole);

            // 2. 状态条
            lblStatus = new Label();
            lblStatus.Dock = DockStyle.Top;
            lblStatus.Height = S(34);
            lblStatus.Font = _fontSmall;
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            lblStatus.Padding = new Padding(S(18), 0, S(18), 0);
            lblStatus.BackColor = Color.FromArgb(234, 239, 245);
            lblStatus.ForeColor = Color.FromArgb(55, 65, 81);
            lblStatus.Text = "●  就绪";

            // 3. 底部通栏输入区
            Panel bottomPanel = new Panel();
            bottomPanel.Dock = DockStyle.Bottom;
            bottomPanel.Height = S(188);
            bottomPanel.BackColor = Color.White;
            bottomPanel.Padding = new Padding(0, S(1), 0, 0);
            bottomPanel.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(colBorder))
                {
                    e.Graphics.DrawLine(pen, 0, 0, bottomPanel.Width, 0);
                }
            };

            FlowLayoutPanel composerTop = new FlowLayoutPanel();
            composerTop.Dock = DockStyle.Top;
            composerTop.Height = S(44);
            composerTop.Padding = new Padding(S(16), S(7), S(16), S(5));
            composerTop.BackColor = Color.White;
            composerTop.WrapContents = false;

            btnImgClip = CreateFlatButton("发剪贴板图", 104, 30, colSecBg, colSecFg, colBorder, colSecHover);
            btnImgClip.Font = _fontSmall;
            btnImgClip.Margin = new Padding(0, 0, S(8), 0);

            btnImgFile = CreateFlatButton("发预览图", 92, 30, colSecBg, colSecFg, colBorder, colSecHover);
            btnImgFile.Font = _fontSmall;
            btnImgFile.Margin = new Padding(0, 0, S(8), 0);
            toolTip.SetToolTip(btnImgFile, "发送可直接在聊天框内预览和一键复制的图片");

            btnSendFile = CreateFlatButton("选择文件", 92, 30, colSecBg, colSecFg, colBorder, colSecHover);
            btnSendFile.Font = _fontSmall;
            btnSendFile.Margin = new Padding(0, 0, S(14), 0);
            toolTip.SetToolTip(btnSendFile, "原样流式发送任意文件（支持多选，单文件最大 1 GB）");

            Label lblComposerHint = new Label();
            lblComposerHint.Text = "支持 Ctrl+V 贴图，或直接将任意文件 / 图片拖入窗口发送";
            lblComposerHint.Font = _fontSmall;
            lblComposerHint.ForeColor = Color.FromArgb(135, 145, 158);
            lblComposerHint.AutoSize = true;
            lblComposerHint.Margin = new Padding(0, S(7), 0, 0);

            composerTop.Controls.Add(btnImgClip);
            composerTop.Controls.Add(btnImgFile);
            composerTop.Controls.Add(btnSendFile);
            composerTop.Controls.Add(lblComposerHint);

            Panel composerFooter = new Panel();
            composerFooter.Dock = DockStyle.Bottom;
            composerFooter.Height = S(50);
            composerFooter.Padding = new Padding(S(16), S(6), S(16), S(10));
            composerFooter.BackColor = Color.White;

            btnSend = CreateFlatButton("发送消息", 118, 34, colPrimary, Color.White, Color.Transparent, colPrimaryHover);
            btnSend.Dock = DockStyle.Right;
            btnSend.Font = _fontBold;

            Label lblSendHint = new Label();
            lblSendHint.Text = "Enter 发送   ·   Shift + Enter 换行";
            lblSendHint.Font = _fontSmall;
            lblSendHint.ForeColor = Color.FromArgb(135, 145, 158);
            lblSendHint.Dock = DockStyle.Right;
            lblSendHint.AutoSize = false;
            lblSendHint.Width = S(230);
            lblSendHint.TextAlign = ContentAlignment.MiddleRight;
            lblSendHint.Padding = new Padding(0, 0, S(14), 0);

            composerFooter.Controls.Add(lblSendHint);
            composerFooter.Controls.Add(btnSend);

            Panel inputHost = new Panel();
            inputHost.Dock = DockStyle.Fill;
            inputHost.Padding = new Padding(S(18), S(2), S(18), S(4));
            inputHost.BackColor = Color.White;

            txtInput = new TextBox();
            txtInput.Dock = DockStyle.Fill;
            txtInput.Multiline = true;
            txtInput.ScrollBars = ScrollBars.Vertical;
            txtInput.AcceptsReturn = true;
            txtInput.BorderStyle = BorderStyle.None;
            txtInput.BackColor = Color.White;
            txtInput.ForeColor = Color.FromArgb(28, 33, 40);
            txtInput.Font = _fontMain;
            txtInput.AllowDrop = true;

            inputHost.Controls.Add(txtInput);

            bottomPanel.Controls.Add(inputHost);
            bottomPanel.Controls.Add(composerFooter);
            bottomPanel.Controls.Add(composerTop);

            // 4. 中间聊天记录区
            chatPanel = new SmoothFlowPanel();
            chatPanel.Dock = DockStyle.Fill;
            chatPanel.FlowDirection = FlowDirection.TopDown;
            chatPanel.WrapContents = false;
            chatPanel.AutoScroll = true;
            chatPanel.BackColor = Color.FromArgb(243, 245, 248);
            chatPanel.Padding = new Padding(S(20), S(14), S(20), S(14));
            chatPanel.AllowDrop = true;

            mainPanel.Controls.Add(chatPanel);
            mainPanel.Controls.Add(bottomPanel);
            mainPanel.Controls.Add(lblStatus);
            mainPanel.Controls.Add(topBar);

            Controls.Add(mainPanel);
            Controls.Add(rolePanel);
            CenterRolePicker();
        }

        private void CenterRolePicker()
        {
            if (rolePanel == null || roleCenterBox == null) return;
            int x = Math.Max(S(16), (rolePanel.ClientSize.Width - roleCenterBox.Width) / 2);
            int y = Math.Max(S(24), (rolePanel.ClientSize.Height - roleCenterBox.Height) / 2 - S(16));
            roleCenterBox.Location = new Point(x, y);
        }

        private void BindEvents()
        {
            btnFindIp.Click += delegate { RunFindVmIpForHost(true); };
            btnCopyVmIp.Click += delegate
            {
                if (!string.IsNullOrEmpty(_localVmIp))
                {
                    try
                    {
                        Clipboard.SetText(_localVmIp);
                        AddSystemNote("已复制本机私网 IP: " + _localVmIp);
                    }
                    catch { }
                }
            };
            btnFirewall.Click += delegate { RunConfigureFirewall(); };
            btnListen.Click += delegate { StartServer(); };
            btnConnect.Click += delegate { StartClient(); };
            btnStop.Click += delegate
            {
                StopAll(_role == AppRole.Vm ? "已停止监听" : "已手动断开连接");
            };
            btnClear.Click += delegate { ClearChat(); };
            btnSwitchRole.Click += delegate { ReturnToRolePicker(); };
            btnSend.Click += delegate { SendTextFromInput(); };
            btnImgClip.Click += delegate { SendClipboardImage(); };
            btnImgFile.Click += delegate { PickAndSendImage(); };
            btnSendFile.Click += delegate { PickAndSendFiles(); };

            txtPort.TextChanged += delegate
            {
                if (_role == AppRole.Vm) RefreshVmFirewallButtonState();
            };

            txtInput.KeyDown += TxtInput_KeyDown;
            chatPanel.SizeChanged += delegate { ReflowBubbles(); };

            DragEnter += ChatForm_DragEnter;
            DragDrop += ChatForm_DragDrop;
            chatPanel.DragEnter += ChatForm_DragEnter;
            chatPanel.DragDrop += ChatForm_DragDrop;
            txtInput.DragEnter += ChatForm_DragEnter;
            txtInput.DragDrop += ChatForm_DragDrop;

            FormClosing += delegate
            {
                StopAll(null);
                DisposeBitmaps();
                CleanupTempFiles();
                _fontHero.Dispose();
                _fontCardTitle.Dispose();
                _fontMain.Dispose();
                _fontBold.Dispose();
                _fontSmall.Dispose();
            };
        }

        private void ApplyArgsOrStartPicker(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                string mode = args[0].ToLowerInvariant();
                if (mode == "listen")
                {
                    if (args.Length >= 2) txtPort.Text = args[1];
                    Shown += delegate { SelectRole(AppRole.Vm, true); };
                    return;
                }
                else if (mode == "connect")
                {
                    if (args.Length >= 2) txtIp.Text = args[1];
                    if (args.Length >= 3) txtPort.Text = args[2];
                    Shown += delegate { SelectRole(AppRole.Host, true); };
                    return;
                }
            }

            Shown += delegate { DetectRoleRecommendation(); };
        }

        private void DetectRoleRecommendation()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string switchIp = GetHostDefaultSwitchIp();
                string local172 = GetLocalPrivate172Ip();
                Ui(delegate
                {
                    if (switchIp != null)
                    {
                        lblHostBadge.Text = "推荐  ·  已检测到 Hyper-V 交换机";
                        lblHostBadge.Visible = true;
                        lblVmBadge.Visible = false;
                        lblRoleDetectHint.Text = "环境检测：本机含 Hyper-V Default Switch (" + switchIp + ")，推荐选择“宿主机”";
                    }
                    else if (local172 != null)
                    {
                        lblVmBadge.Text = "推荐  ·  已检测到虚拟机私网 IP";
                        lblVmBadge.BackColor = Color.FromArgb(232, 248, 244);
                        lblVmBadge.Visible = true;
                        lblHostBadge.Visible = false;
                        lblRoleDetectHint.Text = "环境检测：本机私网 IP 为 " + local172 + "，推荐选择“虚拟机 (VM)”";
                    }
                    else
                    {
                        lblRoleDetectHint.Text = "请按当前运行环境选择角色，选定后将自动隐藏无关控件";
                    }
                });
            });
        }

        private void SelectRole(AppRole role, bool autoStart)
        {
            StopAll(null);
            _role = role;

            bool isHost = (role == AppRole.Host);

            topBar.SuspendLayout();

            lblIp.Visible = isHost;
            ipWrap.Visible = isHost;
            btnFindIp.Visible = isHost;
            btnConnect.Visible = isHost;

            lblVmIpInfo.Visible = !isHost;
            btnCopyVmIp.Visible = !isHost;
            btnFirewall.Visible = !isHost;
            btnListen.Visible = !isHost;

            if (isHost)
            {
                Text = "VmChat - 宿主机端（主动连接）";
                lblRoleBadge.Text = "宿主机";
                lblRoleBadge.BackColor = Color.FromArgb(0, 114, 206);
                lblPort.Text = "端口";
                btnStop.Text = "断开";
            }
            else
            {
                Text = "VmChat - 虚拟机端（等待宿主机接入）";
                lblRoleBadge.Text = "虚拟机";
                lblRoleBadge.BackColor = Color.FromArgb(16, 124, 108);
                lblPort.Text = "监听端口";
                btnStop.Text = "停止监听";
            }

            topBar.ResumeLayout(true);

            rolePanel.Visible = false;
            mainPanel.Visible = true;
            SetRunningUi(false);

            if (isHost)
            {
                if (autoStart)
                {
                    StartClient();
                }
                else
                {
                    SetStatus("宿主机模式：正在自动查找虚拟机 IP...", Color.FromArgb(234, 239, 245));
                    RunFindVmIpForHost(false);
                }
            }
            else
            {
                RefreshLocalVmIp();
                RefreshVmFirewallButtonState();
                if (autoStart)
                {
                    StartServer();
                }
            }
        }

        private void ReturnToRolePicker()
        {
            StopAll(null);
            _role = AppRole.None;
            Text = "VmChat - 选择运行角色";
            mainPanel.Visible = false;
            rolePanel.Visible = true;
            CenterRolePicker();
            DetectRoleRecommendation();
        }

        // ==================== 环境检测、查 IP 与防火墙 ====================

        private static bool IsPrivate172(IPAddress addr)
        {
            byte[] b = addr.GetAddressBytes();
            return b.Length == 4 && b[0] == 172 && b[1] >= 16 && b[1] <= 31;
        }

        private static string GetHostDefaultSwitchIp()
        {
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    string name = nic.Name ?? "";
                    string desc = nic.Description ?? "";
                    bool isDefaultSwitch =
                        name.IndexOf("Default Switch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (name.IndexOf("vEthernet", StringComparison.OrdinalIgnoreCase) >= 0 &&
                         desc.IndexOf("Hyper-V Virtual Ethernet", StringComparison.OrdinalIgnoreCase) >= 0);

                    if (!isDefaultSwitch) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    for (int j = 0; j < props.UnicastAddresses.Count; j++)
                    {
                        IPAddress addr = props.UnicastAddresses[j].Address;
                        if (addr.AddressFamily == AddressFamily.InterNetwork && IsPrivate172(addr))
                            return addr.ToString();
                    }
                }
            }
            catch { }
            return null;
        }

        private static string GetLocalPrivate172Ip()
        {
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    for (int j = 0; j < props.UnicastAddresses.Count; j++)
                    {
                        IPAddress addr = props.UnicastAddresses[j].Address;
                        if (addr.AddressFamily == AddressFamily.InterNetwork && IsPrivate172(addr))
                            return addr.ToString();
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool IsCurrentProcessAdmin()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(id);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static List<string> FindVmIpsFromArp(string switchIp)
        {
            List<string> preferred = new List<string>();
            List<string> others = new List<string>();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("arp.exe", "-a");
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.CreateNoWindow = true;

                string output;
                using (Process p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                }

                string[] lines = output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                bool inSection = false;
                Regex entryRe = new Regex(@"^\s*(172\.(?:1[6-9]|2[0-9]|3[0-1])\.\d{1,3}\.\d{1,3})\s+([0-9a-fA-F]{2}(?:-[0-9a-fA-F]{2}){5})\s+\S+");

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (line.IndexOf("---", StringComparison.Ordinal) >= 0)
                    {
                        inSection = (line.IndexOf(switchIp, StringComparison.Ordinal) >= 0);
                        continue;
                    }
                    if (!inSection) continue;

                    Match m = entryRe.Match(line);
                    if (!m.Success) continue;

                    string ip = m.Groups[1].Value;
                    string mac = m.Groups[2].Value.ToLowerInvariant();
                    if (ip == switchIp || mac == "ff-ff-ff-ff-ff-ff") continue;
                    if (ip.EndsWith(".255") || ip.EndsWith(".0")) continue;

                    if (mac.StartsWith("00-15-5d-"))
                    {
                        if (!preferred.Contains(ip)) preferred.Add(ip);
                    }
                    else
                    {
                        if (!others.Contains(ip)) others.Add(ip);
                    }
                }
            }
            catch { }

            preferred.AddRange(others);
            return preferred;
        }

        private static List<string> FindVmIpsViaPowerShell(bool allowElevation)
        {
            List<string> result = new List<string>();
            string tempFile = Path.Combine(Path.GetTempPath(), "vmchat_ip_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                bool isAdmin = IsCurrentProcessAdmin();
                if (!isAdmin && !allowElevation) return result;

                string safePath = tempFile.Replace("'", "''");
                string psArgs = "-NoProfile -ExecutionPolicy Bypass -Command \"" +
                    "$ips = Get-VMNetworkAdapter -VMName * -ErrorAction SilentlyContinue | " +
                    "ForEach-Object { $_.IPAddresses } | " +
                    "Where-Object { $_ -match '^172\\.(1[6-9]|2[0-9]|3[0-1])\\.' }; " +
                    "if ($ips) { $ips | Set-Content -Path '" + safePath + "' -Encoding UTF8 }\"";

                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", psArgs);
                if (isAdmin)
                {
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                }
                else
                {
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                }

                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(15000);
                }

                if (File.Exists(tempFile))
                {
                    string[] lines = File.ReadAllLines(tempFile, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string ip = lines[i].Trim();
                        if (ip.Length > 0 && !result.Contains(ip)) result.Add(ip);
                    }
                }
            }
            catch { }
            finally
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
            return result;
        }

        private void RunFindVmIpForHost(bool manualClick)
        {
            if (manualClick) btnFindIp.Enabled = false;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string switchIp = GetHostDefaultSwitchIp();
                    List<string> ips = new List<string>();
                    string source = "ARP";

                    if (switchIp != null)
                    {
                        ips = FindVmIpsFromArp(switchIp);
                    }
                    if (ips.Count == 0 && manualClick)
                    {
                        ips = FindVmIpsViaPowerShell(true);
                        source = "Hyper-V";
                    }

                    Ui(delegate
                    {
                        if (_role != AppRole.Host) return;

                        if (ips.Count > 0)
                        {
                            txtIp.Text = ips[0];
                            if (!_running)
                                SetStatus("已自动填入虚拟机 IP (" + ips[0] + ")，请确认虚拟机端已点“开始监听”，再点“连接虚拟机”", Color.FromArgb(234, 239, 245));
                            if (manualClick)
                                AddSystemNote("已查到虚拟机 IP: " + string.Join(", ", ips.ToArray()) + " [" + source + "]");
                        }
                        else
                        {
                            if (manualClick)
                                AddSystemNote("未查到运行中的虚拟机 IP（请确认虚拟机已开机，或直接从虚拟机端顶部复制 IP 填入）");
                            else if (!_running)
                                SetStatus("暂未缓存到虚拟机 IP：可点“自动查 IP”，或手动填入虚拟机端显示的本机 IP 后点“连接虚拟机”", Color.FromArgb(234, 239, 245));
                        }
                    });
                }
                finally
                {
                    if (manualClick) Ui(delegate { if (!_running) btnFindIp.Enabled = true; });
                }
            });
        }

        private void RefreshLocalVmIp()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string ip = GetLocalPrivate172Ip();
                Ui(delegate
                {
                    if (_role != AppRole.Vm) return;
                    _localVmIp = ip;
                    if (ip != null)
                    {
                        lblVmIpInfo.Text = "本机 IP: " + ip;
                        btnCopyVmIp.Enabled = true;
                        if (!_running)
                            SetStatus("虚拟机模式就绪（本机 IP: " + ip + "）：点击“开始监听”即可等待宿主机连入", Color.FromArgb(234, 239, 245));
                    }
                    else
                    {
                        lblVmIpInfo.Text = "本机 IP: 未检测到私网";
                        btnCopyVmIp.Enabled = false;
                        if (!_running)
                            SetStatus("未检测到 172.16.0.0/12 私网 IP，请检查虚拟机网络是否已连接 Default Switch", Color.FromArgb(255, 244, 206));
                    }
                });
            });
        }

        private static bool? CheckFirewallRuleExists(int port)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", false))
                {
                    if (key == null) return null;
                    string[] names = key.GetValueNames();
                    Regex nameRe = new Regex(@"(^|\|)Name=" + Regex.Escape(FW_RULE_NAME) + @"(\||$)", RegexOptions.IgnoreCase);
                    Regex portRe = new Regex(@"(^|\|)LPort=" + port + @"(\||$)", RegexOptions.IgnoreCase);

                    for (int i = 0; i < names.Length; i++)
                    {
                        string val = key.GetValue(names[i]) as string;
                        if (string.IsNullOrEmpty(val)) continue;
                        if (val.IndexOf("Active=TRUE", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            nameRe.IsMatch(val) &&
                            portRe.IsMatch(val))
                        {
                            return true;
                        }
                    }
                    return false;
                }
            }
            catch
            {
                return null;
            }
        }

        private void RefreshVmFirewallButtonState()
        {
            int port;
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                btnFirewall.Text = "放行私网端口";
                btnFirewall.ForeColor = Color.FromArgb(36, 44, 54);
                return;
            }

            bool? ok = CheckFirewallRuleExists(port);
            if (ok.HasValue && ok.Value)
            {
                btnFirewall.Text = "私网已放行 ✓";
                btnFirewall.ForeColor = Color.FromArgb(16, 124, 108);
            }
            else
            {
                btnFirewall.Text = "放行私网端口";
                btnFirewall.ForeColor = Color.FromArgb(36, 44, 54);
            }
        }

        private bool ConfirmHostActionGuard(string actionName)
        {
            string switchIp = GetHostDefaultSwitchIp();
            if (switchIp == null) return true;

            DialogResult dr = MessageBox.Show(
                "检测到本机存在 Hyper-V Default Switch (" + switchIp + ")，疑似宿主机！\r\n\r\n" +
                "为保持沙盒隔离，宿主机不应放行端口或监听。建议点击“切换角色”进入“宿主机模式”。\r\n\r\n" +
                "确定仍要在本机执行“" + actionName + "”吗？",
                "隔离安全提醒",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            return dr == DialogResult.Yes;
        }

        private bool ExecuteAddFirewallRule(int port)
        {
            try
            {
                string cmdArgs = "/c netsh advfirewall firewall delete rule name=\"" + FW_RULE_NAME + "\" >nul 2>&1 & " +
                    "netsh advfirewall firewall add rule name=\"" + FW_RULE_NAME + "\" dir=in action=allow " +
                    "protocol=TCP localport=" + port + " remoteip=" + FW_REMOTE_SUBNET;

                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", cmdArgs);
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.WindowStyle = ProcessWindowStyle.Hidden;

                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(15000);
                    if (p.ExitCode == 0)
                    {
                        AddSystemNote("防火墙已放行：仅允许私网 " + FW_REMOTE_SUBNET + " 访问 TCP 端口 " + port + "（规则名: " + FW_RULE_NAME + "）");
                        RefreshVmFirewallButtonState();
                        return true;
                    }
                    else
                    {
                        AddSystemNote("防火墙配置失败，退出码: " + p.ExitCode);
                        return false;
                    }
                }
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223)
                    AddSystemNote("已取消管理员授权，未修改防火墙规则");
                else
                    AddSystemNote("提权配置防火墙失败: " + ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                AddSystemNote("配置防火墙异常: " + ex.Message);
                return false;
            }
        }

        private void RunConfigureFirewall()
        {
            int port;
            if (!TryGetPort(out port)) return;
            if (!ConfirmHostActionGuard("放行私网端口")) return;

            if (ExecuteAddFirewallRule(port))
            {
                if (!_running)
                    SetStatus("已放行私网端口 " + port + "，现在点击“开始监听”即可等待宿主机连接", Color.FromArgb(216, 243, 224));
            }
        }

        // ==================== 网络连接与收发核心 ====================

        private bool TryGetPort(out int port)
        {
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                MessageBox.Show("端口必须是 1 到 65535 之间的整数。", "参数错误");
                return false;
            }
            return true;
        }

        private void SetRunningUi(bool running)
        {
            Ui(delegate
            {
                btnListen.Enabled = !running;
                btnConnect.Enabled = !running;
                btnFirewall.Enabled = !running;
                btnFindIp.Enabled = !running;
                txtIp.Enabled = !running;
                txtPort.Enabled = !running;

                Color boxBg = running ? Color.FromArgb(242, 244, 247) : Color.White;
                ipWrap.BackColor = boxBg;
                txtIp.BackColor = boxBg;
                portWrap.BackColor = boxBg;
                txtPort.BackColor = boxBg;

                btnStop.Enabled = running;
            });
        }

        private void SetStatus(string text, Color bg)
        {
            Ui(delegate
            {
                lblStatus.Text = "●  " + text;
                lblStatus.BackColor = bg;
            });
        }

        private void StartServer()
        {
            int port;
            if (!TryGetPort(out port)) return;
            if (!ConfirmHostActionGuard("开始监听")) return;

            bool? fwOk = CheckFirewallRuleExists(port);
            if (fwOk.HasValue && !fwOk.Value)
            {
                DialogResult dr = MessageBox.Show(
                    "检测到 Windows 防火墙尚未放行私网访问端口 " + port + "。\r\n" +
                    "是否立即通过管理员权限一键放行（仅限 " + FW_REMOTE_SUBNET + "）并开始监听？",
                    "首次监听放行端口",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (dr == DialogResult.Yes)
                {
                    ExecuteAddFirewallRule(port);
                }
            }

            StopAll(null);
            _running = true;
            SetRunningUi(true);
            string localIp = GetLocalPrivate172Ip();
            _localVmIp = localIp;
            string listenHint = (localIp != null ? localIp + ":" : "端口 ") + port;
            SetStatus("正在监听 " + listenHint + "，等待宿主机连入...", Color.FromArgb(255, 244, 206));

            Thread t = new Thread(delegate ()
            {
                try
                {
                    TcpListener listener = new TcpListener(IPAddress.Any, port);
                    listener.Start();
                    lock (_stateLock) { _listener = listener; }

                    while (_running)
                    {
                        TcpClient incoming = listener.AcceptTcpClient();
                        incoming.NoDelay = true;

                        TcpClient oldClient = null;
                        lock (_stateLock)
                        {
                            oldClient = _client;
                            _client = incoming;
                            _stream = incoming.GetStream();
                        }
                        if (oldClient != null)
                        {
                            try { oldClient.Close(); } catch { }
                        }

                        string remote = incoming.Client.RemoteEndPoint.ToString();
                        SetStatus("已与宿主机建立双向连接 (" + remote + ")", Color.FromArgb(216, 243, 224));
                        AddSystemNote("宿主机已接入 (" + remote + ")");

                        ReceiveLoop(incoming, true, listenHint);
                    }
                }
                catch (Exception ex)
                {
                    if (_running)
                    {
                        AddSystemNote("监听失败: " + ex.Message);
                        StopAll("监听异常已停止");
                    }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void StartClient()
        {
            int port;
            if (!TryGetPort(out port)) return;

            string ip = txtIp.Text.Trim();
            if (string.IsNullOrEmpty(ip))
            {
                MessageBox.Show("请先点“自动查 IP”或手动填入虚拟机端显示的本机 IP。", "参数错误");
                return;
            }

            StopAll(null);
            _running = true;
            SetRunningUi(true);
            SetStatus("正在连接虚拟机 " + ip + ":" + port + " ...", Color.FromArgb(255, 244, 206));

            Thread t = new Thread(delegate ()
            {
                try
                {
                    TcpClient client = new TcpClient();
                    client.NoDelay = true;
                    IAsyncResult ar = client.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000, false))
                    {
                        try { client.Close(); } catch { }
                        throw new TimeoutException("连接超时（请确认虚拟机端已点“开始监听”且已放行私网端口，或检查 singbox_tun 是否直连 172.16.0.0/12）");
                    }
                    client.EndConnect(ar);

                    lock (_stateLock)
                    {
                        _client = client;
                        _stream = client.GetStream();
                    }

                    SetStatus("已连接到虚拟机 " + ip + ":" + port + "，现在可以双向收发消息、图片与文件", Color.FromArgb(216, 243, 224));
                    AddSystemNote("已建立双向连接 (" + ip + ":" + port + ")");
                    ReceiveLoop(client, false, ip + ":" + port);
                }
                catch (Exception ex)
                {
                    if (_running)
                    {
                        AddSystemNote("连接失败: " + ex.Message);
                        StopAll("连接失败，未连接");
                    }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void ReceiveLoop(TcpClient myClient, bool isServer, string listenHint)
        {
            try
            {
                NetworkStream stream = myClient.GetStream();
                byte[] typeBuf = new byte[1];
                byte[] len4Buf = new byte[4];

                while (_running)
                {
                    if (!ReadExact(stream, typeBuf, 1)) break;
                    byte msgType = typeBuf[0];

                    if (msgType == TYPE_TEXT)
                    {
                        if (!ReadExact(stream, len4Buf, 4)) break;
                        int len = ReadInt32BigEndian(len4Buf);
                        if (len < 0 || len > MAX_TEXT_BYTES)
                            throw new InvalidDataException("文本体积超限");

                        byte[] payload = new byte[len];
                        if (!ReadExact(stream, payload, len)) break;
                        string text = Encoding.UTF8.GetString(payload);
                        AddTextBubble(false, text);
                    }
                    else if (msgType == TYPE_IMAGE)
                    {
                        if (!ReadExact(stream, len4Buf, 4)) break;
                        int len = ReadInt32BigEndian(len4Buf);
                        if (len <= 0 || len > MAX_IMAGE_BYTES)
                            throw new InvalidDataException("图片体积超限");

                        byte[] payload = new byte[len];
                        if (!ReadExact(stream, payload, len)) break;

                        Bitmap bmp = DecodeBitmapSafely(payload);
                        if (bmp != null)
                            AddImageBubble(false, bmp);
                        else
                            AddSystemNote("收到无法解析的图片数据，已忽略");
                    }
                    else if (msgType == TYPE_FILE)
                    {
                        if (!ReceiveFileFrame(stream)) break;
                    }
                    else
                    {
                        throw new InvalidDataException("未知消息类型: " + msgType + "（请确保两端均已更新到新版 VmChat）");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running) AddSystemNote("连接中断: " + ex.Message);
            }
            finally
            {
                bool wasCurrent = false;
                lock (_stateLock)
                {
                    if (_client == myClient)
                    {
                        _client = null;
                        _stream = null;
                        wasCurrent = true;
                    }
                }
                try { myClient.Close(); } catch { }

                if (wasCurrent && _running)
                {
                    if (isServer)
                    {
                        SetStatus("宿主机已断开，继续监听 " + listenHint + "...", Color.FromArgb(255, 244, 206));
                        AddSystemNote("宿主机已断开，等待重新连入...");
                    }
                    else
                    {
                        StopAll("虚拟机端已断开连接");
                    }
                }
            }
        }

        private bool ReceiveFileFrame(NetworkStream stream)
        {
            byte[] nameLenBuf = new byte[2];
            if (!ReadExact(stream, nameLenBuf, 2)) return false;
            int nameLen = (nameLenBuf[0] << 8) | nameLenBuf[1];
            if (nameLen <= 0 || nameLen > MAX_FILENAME_BYTES)
                throw new InvalidDataException("文件名长度异常");

            byte[] nameBytes = new byte[nameLen];
            if (!ReadExact(stream, nameBytes, nameLen)) return false;
            string safeName = SanitizeFileName(Encoding.UTF8.GetString(nameBytes));

            byte[] sizeBuf = new byte[8];
            if (!ReadExact(stream, sizeBuf, 8)) return false;
            long fileSize = ReadInt64BigEndian(sizeBuf);
            if (fileSize < 0 || fileSize > MAX_FILE_BYTES)
                throw new InvalidDataException("文件大小超过 1 GB 上限或数据异常");

            Directory.CreateDirectory(_tempRecvDir);
            string tempPath = Path.Combine(_tempRecvDir, "recv_" + Guid.NewGuid().ToString("N") + ".tmp");
            FileBubbleHandle handle = CreateFileBubbleSync(false, safeName, fileSize, tempPath, null, "接收中 0%");

            bool completed = false;
            try
            {
                byte[] buf = new byte[STREAM_CHUNK_SIZE];
                long remaining = fileSize;
                long received = 0;
                int lastTick = Environment.TickCount;

                using (FileStream fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    while (remaining > 0)
                    {
                        int want = (int)Math.Min((long)buf.Length, remaining);
                        int n = stream.Read(buf, 0, want);
                        if (n <= 0)
                        {
                            UpdateFileBubble(handle, 0, "接收中断（连接已关闭）", false, true);
                            return false;
                        }
                        fs.Write(buf, 0, n);
                        remaining -= n;
                        received += n;

                        int now = Environment.TickCount;
                        if (remaining == 0 || unchecked(now - lastTick) >= 100)
                        {
                            lastTick = now;
                            int pct = fileSize > 0 ? (int)((received * 100L) / fileSize) : 100;
                            UpdateFileBubble(handle, pct, "接收中 " + pct + "%", false, false);
                        }
                    }
                    fs.Flush();
                }

                lock (_tempLock) { _tempFiles.Add(tempPath); }
                completed = true;
                UpdateFileBubble(handle, 100, "已接收（暂存隔离区，点击“另存为”保存）", true, false);
                return true;
            }
            catch (Exception ex)
            {
                UpdateFileBubble(handle, 0, "接收失败: " + ex.Message, false, true);
                throw;
            }
            finally
            {
                if (!completed)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            }
        }

        private static int ReadInt32BigEndian(byte[] b)
        {
            return (b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3];
        }

        private static long ReadInt64BigEndian(byte[] b)
        {
            long v = 0;
            for (int i = 0; i < 8; i++)
            {
                v = (v << 8) | b[i];
            }
            return v;
        }

        private static void WriteInt64BigEndian(byte[] b, int offset, long value)
        {
            for (int i = 0; i < 8; i++)
            {
                b[offset + i] = (byte)((value >> ((7 - i) * 8)) & 0xFF);
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = stream.Read(buffer, offset, count - offset);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        private static string SanitizeFileName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "file.bin";
            string name = raw.Replace('\\', '/');
            int slash = name.LastIndexOf('/');
            if (slash >= 0) name = name.Substring(slash + 1);

            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                bool bad = ch < 32;
                if (!bad)
                {
                    for (int j = 0; j < invalid.Length; j++)
                    {
                        if (ch == invalid[j]) { bad = true; break; }
                    }
                }
                sb.Append(bad ? '_' : ch);
            }

            string clean = sb.ToString().Trim().TrimEnd('.');
            if (clean.Length == 0 || clean == "." || clean == "..") return "file.bin";

            string baseName = Path.GetFileNameWithoutExtension(clean).ToUpperInvariant();
            for (int i = 0; i < RESERVED_WIN_NAMES.Length; i++)
            {
                if (baseName == RESERVED_WIN_NAMES[i])
                {
                    clean = "_" + clean;
                    break;
                }
            }
            return clean;
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes < 1024L) return bytes + " B";
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024.0)).ToString("0.00") + " MB";
            return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.00") + " GB";
        }

        private static Bitmap DecodeBitmapSafely(byte[] bytes)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(bytes))
                using (Image img = Image.FromStream(ms))
                {
                    return new Bitmap(img);
                }
            }
            catch
            {
                return null;
            }
        }

        private void StopAll(string statusMessage)
        {
            _running = false;
            TcpListener listenerToStop;
            TcpClient clientToClose;

            lock (_stateLock)
            {
                listenerToStop = _listener;
                clientToClose = _client;
                _listener = null;
                _client = null;
                _stream = null;
            }

            if (listenerToStop != null)
            {
                try { listenerToStop.Stop(); } catch { }
            }
            if (clientToClose != null)
            {
                try { clientToClose.Close(); } catch { }
            }

            SetRunningUi(false);
            if (statusMessage != null)
            {
                SetStatus(statusMessage, Color.FromArgb(234, 239, 245));
            }
        }

        private bool IsConnected()
        {
            lock (_stateLock)
            {
                return _stream != null && _client != null && _client.Connected;
            }
        }

        private void SendPacketAsync(byte type, byte[] payload)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    NetworkStream stream;
                    lock (_stateLock) { stream = _stream; }
                    if (stream == null)
                    {
                        AddSystemNote("发送失败：当前未建立连接");
                        return;
                    }

                    int len = payload.Length;
                    byte[] header = new byte[5];
                    header[0] = type;
                    header[1] = (byte)((len >> 24) & 0xFF);
                    header[2] = (byte)((len >> 16) & 0xFF);
                    header[3] = (byte)((len >> 8) & 0xFF);
                    header[4] = (byte)(len & 0xFF);

                    lock (_sendLock)
                    {
                        stream.Write(header, 0, 5);
                        if (len > 0) stream.Write(payload, 0, len);
                        stream.Flush();
                    }
                }
                catch (Exception ex)
                {
                    AddSystemNote("发送失败: " + ex.Message);
                }
            });
        }

        private void SendFileByPath(string path)
        {
            if (!IsConnected())
            {
                AddSystemNote("尚未建立连接，无法发送文件");
                return;
            }

            if (!File.Exists(path))
            {
                AddSystemNote("文件不存在: " + path);
                return;
            }

            FileInfo fi;
            try
            {
                fi = new FileInfo(path);
            }
            catch (Exception ex)
            {
                AddSystemNote("无法读取文件信息: " + ex.Message);
                return;
            }

            if (fi.Length > MAX_FILE_BYTES)
            {
                MessageBox.Show("文件 " + fi.Name + " 超过单文件 1 GB 上限。", "提示");
                return;
            }

            string fileName = SanitizeFileName(fi.Name);
            byte[] nameBytes = Encoding.UTF8.GetBytes(fileName);
            if (nameBytes.Length > MAX_FILENAME_BYTES)
            {
                MessageBox.Show("文件名过长，请重命名后再发送。", "提示");
                return;
            }

            long fileSize = fi.Length;
            FileBubbleHandle handle = CreateFileBubbleSync(true, fileName, fileSize, null, path, "排队等待发送...");

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    byte[] header = new byte[1 + 2 + nameBytes.Length + 8];
                    header[0] = TYPE_FILE;
                    header[1] = (byte)((nameBytes.Length >> 8) & 0xFF);
                    header[2] = (byte)(nameBytes.Length & 0xFF);
                    Buffer.BlockCopy(nameBytes, 0, header, 3, nameBytes.Length);
                    WriteInt64BigEndian(header, 3 + nameBytes.Length, fileSize);

                    byte[] buf = new byte[STREAM_CHUNK_SIZE];
                    long sent = 0;
                    int lastTick = Environment.TickCount;

                    lock (_sendLock)
                    {
                        NetworkStream stream;
                        lock (_stateLock) { stream = _stream; }
                        if (stream == null)
                        {
                            UpdateFileBubble(handle, 0, "发送失败：连接已断开", false, true);
                            return;
                        }

                        UpdateFileBubble(handle, 0, "发送中 0%", false, false);
                        stream.Write(header, 0, header.Length);

                        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            long remaining = fileSize;
                            while (remaining > 0)
                            {
                                int want = (int)Math.Min((long)buf.Length, remaining);
                                int n = fs.Read(buf, 0, want);
                                if (n <= 0)
                                    throw new EndOfStreamException("文件在传输期间被修改或截断");

                                stream.Write(buf, 0, n);
                                remaining -= n;
                                sent += n;

                                int now = Environment.TickCount;
                                if (remaining == 0 || unchecked(now - lastTick) >= 100)
                                {
                                    lastTick = now;
                                    int pct = fileSize > 0 ? (int)((sent * 100L) / fileSize) : 100;
                                    UpdateFileBubble(handle, pct, "发送中 " + pct + "%", false, false);
                                }
                            }
                        }
                        stream.Flush();
                    }

                    UpdateFileBubble(handle, 100, "已发送", true, false);
                }
                catch (Exception ex)
                {
                    UpdateFileBubble(handle, 0, "发送失败: " + ex.Message, false, true);
                }
            });
        }

        // ==================== 消息发送与气泡渲染 ====================

        private string GetPeerName()
        {
            if (_role == AppRole.Host) return "虚拟机";
            if (_role == AppRole.Vm) return "宿主机";
            return "对方";
        }

        private void SendTextFromInput()
        {
            string text = txtInput.Text.TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(text)) return;

            if (!IsConnected())
            {
                AddSystemNote("尚未建立连接，无法发送消息");
                return;
            }

            byte[] data = Encoding.UTF8.GetBytes(text);
            if (data.Length > MAX_TEXT_BYTES)
            {
                MessageBox.Show("文本超过 2 MB 上限。", "提示");
                return;
            }

            txtInput.Clear();
            AddTextBubble(true, text);
            SendPacketAsync(TYPE_TEXT, data);
        }

        private void SendClipboardImage()
        {
            if (!Clipboard.ContainsImage())
            {
                AddSystemNote("当前剪贴板里没有图片");
                return;
            }
            using (Image img = Clipboard.GetImage())
            {
                if (img != null) SendImage(img);
            }
        }

        private void PickAndSendImage()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要发送的预览图片";
                dlg.Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif";
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    SendImageFile(dlg.FileName);
                }
            }
        }

        private void PickAndSendFiles()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要原样发送的文件（可多选）";
                dlg.Filter = "所有文件|*.*";
                dlg.Multiselect = true;
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    for (int i = 0; i < dlg.FileNames.Length; i++)
                    {
                        SendFileByPath(dlg.FileNames[i]);
                    }
                }
            }
        }

        private void SendImageFile(string path)
        {
            try
            {
                byte[] fileBytes = File.ReadAllBytes(path);
                using (MemoryStream ms = new MemoryStream(fileBytes))
                using (Image img = Image.FromStream(ms))
                {
                    SendImage(img);
                }
            }
            catch (Exception ex)
            {
                AddSystemNote("读取图片失败: " + ex.Message);
            }
        }

        private void SendImage(Image img)
        {
            if (!IsConnected())
            {
                AddSystemNote("尚未建立连接，无法发送图片");
                return;
            }

            try
            {
                Bitmap copy = new Bitmap(img);
                byte[] pngBytes;
                using (MemoryStream ms = new MemoryStream())
                {
                    copy.Save(ms, ImageFormat.Png);
                    pngBytes = ms.ToArray();
                }

                if (pngBytes.Length > MAX_IMAGE_BYTES)
                {
                    copy.Dispose();
                    MessageBox.Show("图片转为 PNG 后超过 20 MB 上限，请改用“选择文件”原样发送。", "提示");
                    return;
                }

                AddImageBubble(true, copy);
                SendPacketAsync(TYPE_IMAGE, pngBytes);
            }
            catch (Exception ex)
            {
                AddSystemNote("编码图片失败: " + ex.Message);
            }
        }

        private void TxtInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                SendTextFromInput();
            }
            else if (e.Control && e.KeyCode == Keys.V && Clipboard.ContainsImage())
            {
                e.SuppressKeyPress = true;
                SendClipboardImage();
            }
        }

        private void ChatForm_DragEnter(object sender, DragEventArgs e)
        {
            if (mainPanel.Visible && e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private void ChatForm_DragDrop(object sender, DragEventArgs e)
        {
            if (!mainPanel.Visible) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null) return;

            for (int i = 0; i < files.Length; i++)
            {
                string f = files[i];
                if (Directory.Exists(f))
                {
                    AddSystemNote("暂不支持直接拖入文件夹，请打包为压缩包后再发: " + Path.GetFileName(f));
                    continue;
                }
                if (!File.Exists(f)) continue;

                string ext = Path.GetExtension(f).ToLowerInvariant();
                bool isPreviewImg = (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".gif");
                if (isPreviewImg)
                {
                    try
                    {
                        long len = new FileInfo(f).Length;
                        if (len <= DRAG_IMAGE_PREVIEW_LIMIT)
                        {
                            SendImageFile(f);
                            continue;
                        }
                    }
                    catch { }
                }

                SendFileByPath(f);
            }
        }

        private int GetRowWidth()
        {
            return Math.Max(S(460), chatPanel.ClientSize.Width - S(46));
        }

        private Panel CreateBubbleShell(bool isMe)
        {
            Color bg = isMe ? Color.FromArgb(219, 238, 255) : Color.White;
            Color border = isMe ? Color.FromArgb(180, 214, 245) : Color.FromArgb(218, 224, 232);
            Panel bubble = new Panel();
            bubble.BackColor = bg;
            bubble.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(border))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, bubble.Width - 1, bubble.Height - 1);
                }
            };
            return bubble;
        }

        private void AddSystemNote(string msg)
        {
            Ui(delegate
            {
                Label lbl = new Label();
                lbl.Text = DateTime.Now.ToString("HH:mm:ss") + "   " + msg;
                lbl.ForeColor = Color.FromArgb(115, 125, 138);
                lbl.Font = _fontSmall;
                lbl.TextAlign = ContentAlignment.MiddleCenter;
                lbl.Width = GetRowWidth();
                lbl.AutoSize = false;
                lbl.Height = S(28);
                lbl.Margin = new Padding(0, S(6), 0, S(6));
                lbl.Tag = "sys";
                chatPanel.Controls.Add(lbl);
                chatPanel.ScrollControlIntoView(lbl);
            });
        }

        private void AddTextBubble(bool isMe, string text)
        {
            Ui(delegate
            {
                string display = text.Replace("\r\n", "\n").Replace("\n", "\r\n");

                int rowWidth = GetRowWidth();
                int padX = S(14);
                int padY = S(10);
                int maxBubbleWidth = Math.Min(S(640), (int)(rowWidth * 0.78));
                int contentMaxWidth = Math.Max(S(180), maxBubbleWidth - padX * 2);

                Panel row = new Panel();
                row.Width = rowWidth;
                row.Margin = new Padding(0, S(6), 0, S(6));
                row.Tag = isMe ? "me" : "other";

                Panel bubble = CreateBubbleShell(isMe);

                FlowLayoutPanel header = new FlowLayoutPanel();
                header.AutoSize = true;
                header.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                header.Size = Size.Empty;
                header.WrapContents = false;
                header.Location = new Point(padX, padY);
                header.Margin = new Padding(0);
                header.Padding = new Padding(0);
                header.BackColor = bubble.BackColor;

                Label lblMeta = new Label();
                lblMeta.Text = (isMe ? "我" : GetPeerName()) + "  " + DateTime.Now.ToString("HH:mm:ss");
                lblMeta.ForeColor = Color.FromArgb(115, 125, 138);
                lblMeta.Font = _fontSmall;
                lblMeta.AutoSize = true;
                lblMeta.Margin = new Padding(0, 0, S(12), 0);

                LinkLabel lnkCopy = new LinkLabel();
                lnkCopy.Text = "复制文本";
                lnkCopy.Font = _fontSmall;
                lnkCopy.LinkColor = Color.FromArgb(0, 102, 192);
                lnkCopy.LinkBehavior = LinkBehavior.HoverUnderline;
                lnkCopy.AutoSize = true;
                lnkCopy.Margin = new Padding(0);
                lnkCopy.Click += delegate
                {
                    try { Clipboard.SetText(display); } catch { }
                };

                header.Controls.Add(lblMeta);
                header.Controls.Add(lnkCopy);

                Size headerSize = header.GetPreferredSize(Size.Empty);
                header.Size = headerSize;
                int headerH = Math.Max(S(20), headerSize.Height);

                Size measured = TextRenderer.MeasureText(
                    display,
                    _fontMain,
                    new Size(contentMaxWidth, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl
                );

                int tbWidth = Math.Max(S(150), Math.Min(contentMaxWidth, measured.Width + S(18)));
                int tbHeight = Math.Max(S(26), measured.Height + S(10));
                int bodyTop = padY + headerH + S(8);

                TextBox tb = new TextBox();
                tb.Text = display;
                tb.Font = _fontMain;
                tb.ReadOnly = true;
                tb.TabStop = false;
                tb.Multiline = true;
                tb.WordWrap = true;
                tb.BorderStyle = BorderStyle.None;
                tb.BackColor = bubble.BackColor;
                tb.ForeColor = Color.FromArgb(26, 32, 40);
                tb.Location = new Point(padX, bodyTop);
                tb.Size = new Size(tbWidth, tbHeight);

                int bubbleW = Math.Max(tbWidth + padX * 2, headerSize.Width + padX * 2 + S(6));
                int bubbleH = bodyTop + tbHeight + padY;

                bubble.Controls.Add(header);
                bubble.Controls.Add(tb);
                tb.BringToFront();
                bubble.Size = new Size(bubbleW, bubbleH);
                bubble.Location = new Point(isMe ? Math.Max(0, rowWidth - bubble.Width) : 0, 0);

                row.Height = bubble.Height;
                row.Controls.Add(bubble);
                chatPanel.Controls.Add(row);
                chatPanel.ScrollControlIntoView(row);
            });
        }

        private void AddImageBubble(bool isMe, Bitmap bmp)
        {
            Ui(delegate
            {
                _ownedBitmaps.Add(bmp);

                int rowWidth = GetRowWidth();
                int padX = S(14);
                int padY = S(10);
                int maxW = Math.Min(S(440), (int)(rowWidth * 0.72));
                int maxH = S(320);

                double scale = Math.Min(1.0, Math.Min((double)maxW / bmp.Width, (double)maxH / bmp.Height));
                int dispW = Math.Max(S(72), (int)(bmp.Width * scale));
                int dispH = Math.Max(S(72), (int)(bmp.Height * scale));

                Panel row = new Panel();
                row.Width = rowWidth;
                row.Margin = new Padding(0, S(6), 0, S(6));
                row.Tag = isMe ? "me" : "other";

                Panel bubble = CreateBubbleShell(isMe);

                FlowLayoutPanel header = new FlowLayoutPanel();
                header.AutoSize = true;
                header.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                header.Size = Size.Empty;
                header.WrapContents = false;
                header.Location = new Point(padX, padY);
                header.Margin = new Padding(0);
                header.Padding = new Padding(0);
                header.BackColor = bubble.BackColor;

                Label lblMeta = new Label();
                lblMeta.Text = (isMe ? "我" : GetPeerName()) + "  " + DateTime.Now.ToString("HH:mm:ss") + "  (" + bmp.Width + "×" + bmp.Height + ")";
                lblMeta.ForeColor = Color.FromArgb(115, 125, 138);
                lblMeta.Font = _fontSmall;
                lblMeta.AutoSize = true;
                lblMeta.Margin = new Padding(0, 0, S(12), 0);

                LinkLabel lnkCopy = new LinkLabel();
                lnkCopy.Text = "复制图片";
                lnkCopy.Font = _fontSmall;
                lnkCopy.LinkColor = Color.FromArgb(0, 102, 192);
                lnkCopy.LinkBehavior = LinkBehavior.HoverUnderline;
                lnkCopy.AutoSize = true;
                lnkCopy.Margin = new Padding(0, 0, S(10), 0);
                lnkCopy.Click += delegate
                {
                    try { Clipboard.SetImage(bmp); } catch { }
                };

                LinkLabel lnkSave = new LinkLabel();
                lnkSave.Text = "另存为";
                lnkSave.Font = _fontSmall;
                lnkSave.LinkColor = Color.FromArgb(0, 102, 192);
                lnkSave.LinkBehavior = LinkBehavior.HoverUnderline;
                lnkSave.AutoSize = true;
                lnkSave.Margin = new Padding(0);
                lnkSave.Click += delegate { SaveBitmap(bmp); };

                header.Controls.Add(lblMeta);
                header.Controls.Add(lnkCopy);
                header.Controls.Add(lnkSave);

                Size headerSize = header.GetPreferredSize(Size.Empty);
                header.Size = headerSize;
                int headerH = Math.Max(S(20), headerSize.Height);
                int imgTop = padY + headerH + S(10);

                PictureBox pb = new PictureBox();
                pb.Image = bmp;
                pb.SizeMode = PictureBoxSizeMode.Zoom;
                pb.Location = new Point(padX, imgTop);
                pb.Size = new Size(dispW, dispH);
                pb.Cursor = Cursors.Hand;
                pb.Click += delegate { PreviewBitmap(bmp); };

                int bubbleW = Math.Max(dispW + padX * 2, headerSize.Width + padX * 2 + S(6));
                int bubbleH = imgTop + dispH + padY;

                bubble.Controls.Add(header);
                bubble.Controls.Add(pb);
                pb.BringToFront();
                bubble.Size = new Size(bubbleW, bubbleH);
                bubble.Location = new Point(isMe ? Math.Max(0, rowWidth - bubble.Width) : 0, 0);

                row.Height = bubble.Height;
                row.Controls.Add(bubble);
                chatPanel.Controls.Add(row);
                chatPanel.ScrollControlIntoView(row);
            });
        }

        private FileBubbleHandle CreateFileBubbleSync(
            bool isMe,
            string fileName,
            long fileSize,
            string tempPath,
            string localSourcePath,
            string initialStatus)
        {
            FileBubbleHandle handle = null;
            MethodInvoker builder = delegate
            {
                int rowWidth = GetRowWidth();
                int padX = S(14);
                int padY = S(10);
                int bubbleW = Math.Max(S(330), Math.Min(S(460), (int)(rowWidth * 0.76)));

                Panel row = new Panel();
                row.Width = rowWidth;
                row.Margin = new Padding(0, S(6), 0, S(6));
                row.Tag = isMe ? "me" : "other";

                Panel bubble = CreateBubbleShell(isMe);

                FlowLayoutPanel header = new FlowLayoutPanel();
                header.AutoSize = true;
                header.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                header.Size = Size.Empty;
                header.WrapContents = false;
                header.Location = new Point(padX, padY);
                header.Margin = new Padding(0);
                header.Padding = new Padding(0);
                header.BackColor = bubble.BackColor;

                Label lblMeta = new Label();
                lblMeta.Text = (isMe ? "我" : GetPeerName()) + "  " + DateTime.Now.ToString("HH:mm:ss");
                lblMeta.ForeColor = Color.FromArgb(115, 125, 138);
                lblMeta.Font = _fontSmall;
                lblMeta.AutoSize = true;
                lblMeta.Margin = new Padding(0, 0, S(12), 0);

                LinkLabel lnkAction = new LinkLabel();
                lnkAction.Font = _fontSmall;
                lnkAction.LinkColor = Color.FromArgb(0, 102, 192);
                lnkAction.DisabledLinkColor = Color.FromArgb(160, 168, 178);
                lnkAction.LinkBehavior = LinkBehavior.HoverUnderline;
                lnkAction.AutoSize = true;
                lnkAction.Margin = new Padding(0);

                if (isMe)
                {
                    lnkAction.Text = "定位原文件";
                    lnkAction.Enabled = !string.IsNullOrEmpty(localSourcePath);
                    string srcCapture = localSourcePath;
                    lnkAction.Click += delegate
                    {
                        try
                        {
                            if (!string.IsNullOrEmpty(srcCapture) && File.Exists(srcCapture))
                                Process.Start("explorer.exe", "/select,\"" + srcCapture + "\"");
                        }
                        catch { }
                    };
                }
                else
                {
                    lnkAction.Text = "另存为";
                    lnkAction.Enabled = false;
                    string tmpCapture = tempPath;
                    string nameCapture = fileName;
                    lnkAction.Click += delegate { SaveReceivedFile(tmpCapture, nameCapture); };
                }

                header.Controls.Add(lblMeta);
                header.Controls.Add(lnkAction);

                Size headerSize = header.GetPreferredSize(Size.Empty);
                header.Size = headerSize;
                int headerH = Math.Max(S(20), headerSize.Height);
                int bodyTop = padY + headerH + S(10);

                string ext = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant();
                if (ext.Length == 0) ext = "FILE";
                if (ext.Length > 4) ext = ext.Substring(0, 4);

                int badgeW = S(48);
                int badgeH = S(48);
                Label lblExt = new Label();
                lblExt.Text = ext;
                lblExt.Font = _fontBold;
                lblExt.ForeColor = isMe ? Color.FromArgb(0, 96, 178) : Color.FromArgb(16, 124, 108);
                lblExt.BackColor = isMe ? Color.FromArgb(196, 224, 250) : Color.FromArgb(232, 245, 242);
                lblExt.TextAlign = ContentAlignment.MiddleCenter;
                lblExt.Location = new Point(padX, bodyTop);
                lblExt.Size = new Size(badgeW, badgeH);

                int textLeft = padX + badgeW + S(12);
                int textWidth = Math.Max(S(140), bubbleW - textLeft - padX);

                Label lblName = new Label();
                lblName.Text = fileName;
                lblName.Font = _fontBold;
                lblName.ForeColor = Color.FromArgb(26, 32, 40);
                lblName.BackColor = bubble.BackColor;
                lblName.AutoEllipsis = true;
                lblName.Location = new Point(textLeft, bodyTop + S(2));
                lblName.Size = new Size(textWidth, S(22));
                toolTip.SetToolTip(lblName, fileName);

                Label lblSub = new Label();
                lblSub.Text = FormatFileSize(fileSize) + "  ·  " + initialStatus;
                lblSub.Font = _fontSmall;
                lblSub.ForeColor = Color.FromArgb(100, 110, 124);
                lblSub.BackColor = bubble.BackColor;
                lblSub.AutoEllipsis = true;
                lblSub.Location = new Point(textLeft, bodyTop + S(26));
                lblSub.Size = new Size(textWidth, S(20));

                ProgressBar pbar = new ProgressBar();
                pbar.Minimum = 0;
                pbar.Maximum = 100;
                pbar.Value = 0;
                pbar.Style = ProgressBarStyle.Continuous;
                pbar.Location = new Point(padX, bodyTop + badgeH + S(10));
                pbar.Size = new Size(bubbleW - padX * 2, S(10));

                int bubbleH = pbar.Bottom + padY;

                bubble.Controls.Add(header);
                bubble.Controls.Add(lblExt);
                bubble.Controls.Add(lblName);
                bubble.Controls.Add(lblSub);
                bubble.Controls.Add(pbar);
                lblExt.BringToFront();
                lblName.BringToFront();
                lblSub.BringToFront();
                pbar.BringToFront();

                bubble.Size = new Size(bubbleW, bubbleH);
                bubble.Location = new Point(isMe ? Math.Max(0, rowWidth - bubble.Width) : 0, 0);

                row.Height = bubble.Height;
                row.Controls.Add(bubble);
                chatPanel.Controls.Add(row);
                chatPanel.ScrollControlIntoView(row);

                handle = new FileBubbleHandle();
                handle.StatusLabel = lblSub;
                handle.ProgressBar = pbar;
                handle.ActionLink = lnkAction;
                handle.TempPath = tempPath;
                handle.FileName = fileName;
                handle.FileSize = fileSize;
            };

            if (IsDisposed || !IsHandleCreated) return null;
            if (InvokeRequired)
            {
                try { Invoke(builder); } catch { }
            }
            else
            {
                builder();
            }
            return handle;
        }

        private void UpdateFileBubble(FileBubbleHandle handle, int percent, string statusText, bool finished, bool failed)
        {
            if (handle == null) return;
            Ui(delegate
            {
                int val = Math.Max(0, Math.Min(100, percent));
                if (!handle.ProgressBar.IsDisposed)
                {
                    handle.ProgressBar.Value = val;
                    if (finished || failed) handle.ProgressBar.Visible = false;
                }
                if (!handle.StatusLabel.IsDisposed)
                {
                    handle.StatusLabel.Text = FormatFileSize(handle.FileSize) + "  ·  " + statusText;
                    if (failed)
                        handle.StatusLabel.ForeColor = Color.FromArgb(185, 40, 40);
                    else if (finished)
                        handle.StatusLabel.ForeColor = Color.FromArgb(16, 124, 108);
                }
                if (!handle.ActionLink.IsDisposed && finished && !string.IsNullOrEmpty(handle.TempPath))
                {
                    handle.ActionLink.Enabled = true;
                }
            });
        }

        private void SaveReceivedFile(string tempPath, string suggestedName)
        {
            if (string.IsNullOrEmpty(tempPath) || !File.Exists(tempPath))
            {
                MessageBox.Show("临时文件已不存在（可能已被清屏清理），请让对方重新发送。", "提示");
                return;
            }

            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Title = "保存接收到的文件";
                dlg.Filter = "所有文件|*.*";
                dlg.FileName = suggestedName;
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    string target = dlg.FileName;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            File.Copy(tempPath, target, true);
                            AddSystemNote("已保存文件到: " + target);
                        }
                        catch (Exception ex)
                        {
                            Ui(delegate { MessageBox.Show("保存文件失败: " + ex.Message, "错误"); });
                        }
                    });
                }
            }
        }

        private void SaveBitmap(Bitmap bmp)
        {
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Filter = "PNG 图片|*.png";
                dlg.FileName = "img_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    try { bmp.Save(dlg.FileName, ImageFormat.Png); }
                    catch (Exception ex) { MessageBox.Show("保存失败: " + ex.Message); }
                }
            }
        }

        private void PreviewBitmap(Bitmap bmp)
        {
            Form f = new Form();
            f.AutoScaleMode = AutoScaleMode.None;
            f.Text = "图片预览 (" + bmp.Width + "×" + bmp.Height + ")";
            f.StartPosition = FormStartPosition.CenterParent;
            f.Size = new Size(Math.Min(S(1200), bmp.Width + S(60)), Math.Min(S(860), bmp.Height + S(80)));

            PictureBox pb = new PictureBox();
            pb.Dock = DockStyle.Fill;
            pb.Image = bmp;
            pb.SizeMode = PictureBoxSizeMode.Zoom;
            pb.BackColor = Color.FromArgb(26, 28, 32);

            f.Controls.Add(pb);
            f.Show(this);
        }

        private void ReflowBubbles()
        {
            int rowWidth = GetRowWidth();
            for (int i = 0; i < chatPanel.Controls.Count; i++)
            {
                Control c = chatPanel.Controls[i];
                c.Width = rowWidth;
                string tag = c.Tag as string;
                if (tag == "me" && c.Controls.Count > 0)
                {
                    Control bubble = c.Controls[0];
                    bubble.Left = Math.Max(0, rowWidth - bubble.Width);
                }
            }
        }

        private void ClearChat()
        {
            chatPanel.SuspendLayout();
            for (int i = 0; i < chatPanel.Controls.Count; i++)
            {
                ClearPictureBoxes(chatPanel.Controls[i]);
            }
            chatPanel.Controls.Clear();
            chatPanel.ResumeLayout();
            DisposeBitmaps();
            CleanupTempFiles();
        }

        private static void ClearPictureBoxes(Control root)
        {
            PictureBox pb = root as PictureBox;
            if (pb != null) pb.Image = null;
            for (int i = 0; i < root.Controls.Count; i++)
            {
                ClearPictureBoxes(root.Controls[i]);
            }
        }

        private void DisposeBitmaps()
        {
            for (int i = 0; i < _ownedBitmaps.Count; i++)
            {
                try { _ownedBitmaps[i].Dispose(); } catch { }
            }
            _ownedBitmaps.Clear();
        }

        private void CleanupTempFiles()
        {
            List<string> snapshot;
            lock (_tempLock)
            {
                snapshot = new List<string>(_tempFiles);
                _tempFiles.Clear();
            }
            for (int i = 0; i < snapshot.Count; i++)
            {
                try { if (File.Exists(snapshot[i])) File.Delete(snapshot[i]); } catch { }
            }
            try
            {
                if (Directory.Exists(_tempRecvDir) && Directory.GetFileSystemEntries(_tempRecvDir).Length == 0)
                    Directory.Delete(_tempRecvDir);
            }
            catch { }
        }

        private void Ui(MethodInvoker action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(action); } catch { }
            }
            else
            {
                action();
            }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ChatForm(args));
        }
    }
}