using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace Muse
{
    // 主窗口：WinForms + WebView2（对应 py 的 QMainWindow + QWebEngineView）
    // 每个账号一个独立的 WebView2 环境（UserDataFolder 隔离），首页 https://muse.ai
    public class MainForm : Form
    {
        readonly JObject _settings;
        readonly string _flag;
        readonly string _browserArgs;
        readonly bool _launchedGuess;
        readonly List<string> _accounts = new List<string>();
        readonly Dictionary<string, WebView2> _views = new Dictionary<string, WebView2>();
        readonly Dictionary<string, CoreWebView2Environment> _envs = new Dictionary<string, CoreWebView2Environment>();
        readonly Dictionary<string, AccCard> _accCards = new Dictionary<string, AccCard>();
        readonly HashSet<string> _recentDownloads = new HashSet<string>();
        readonly Dictionary<WebView2, LoadState> _loadStates = new Dictionary<WebView2, LoadState>();

        FlowLayoutPanel _bar;
        Panel _topPanel;
        Panel _accHost;
        FlowLayoutPanel _leftBar;
        Button _cfgBtn;
        Button _accBtn;
        ContextMenuStrip _cfgMenu;
        ContextMenuStrip _accMenu;
        Label _nodeLabel;
        Panel _host;
        Panel _sidePanel;          // 左侧账号栏（v34）
        FlowLayoutPanel _sideCards;
        StatusStrip _status;
        ToolStripStatusLabel _statusLabel, _lineLabel, _egressLabel, _speedLabel, _clockLabel, _dlLabel;
        int _statusSeq;   // 状态栏消息序号：新消息到时，旧消息的定时清理不再生效
        ToolStripProgressBar _dlBar;
        System.Windows.Forms.Timer _clockTimer, _nodeTimer, _lineTimer, _guardTimer, _spaceTimer, _cacheTimer, _optTimer;
        bool _egressBusy = false;   // 出口自检进行中（防重入）
        int _egressAutoTries = 0;   // 启动自检失败重试次数
        // 额度显示（v33）：每账号一份，按钮上显示剩余百分比，悬停看详情
        readonly Dictionary<string, QuotaInfo> _quotas = new Dictionary<string, QuotaInfo>();
        readonly HashSet<string> _quotaBusy = new HashSet<string>();
        readonly Dictionary<string, DateTime> _quotaAttempt = new Dictionary<string, DateTime>();
        readonly Dictionary<string, DateTime> _quotaHintAt = new Dictionary<string, DateTime>();
        readonly Dictionary<string, int> _quotaRetries = new Dictionary<string, int>();
        ToolTip _quotaTip;
        System.Windows.Forms.Timer _quotaTimer;
        string _quotaActionId;   // Server Action id，失效时抓首页 JS 自愈并落盘
        bool _flushedLogin = false; // 退出落盘只做一次
        bool _loadPromptDone = false;
        NotifyIcon _tray;
        bool _trayHintShown = false;
        string _currentAccount;

        class LoadState
        {
            public DateTime Since;
            public int Retries;
            public bool WasIn;
            public bool DropNoted;
            public string Account = "";
        }

        // 左侧账号栏卡片（v34）：名称 + 剩余额度 + 额度条 + 套餐/重置，点卡片切换
        class AccCard
        {
            public Panel Root;
            public Label Name;
            public Label Pct;
            public Panel BarBg;
            public Panel BarFill;
            public Label Sub;
        }

        // 失效切换状态（对应 py 的 fail_state）
        class FailState
        {
            public int N;
            public bool Busy;
            public bool Alerted;
            public DateTime Since;
            public bool NoRegNoted;
        }
        readonly FailState _fail = new FailState();
        // 线路巡检状态（对应 py 的 line_state）
        class LineState
        {
            public string Name;
            public DateTime DelayT;
            public bool Busy;
            public string Group;
            public int Mis;
        }
        readonly LineState _lineState = new LineState();
        // 守卫状态（对应 py 的 guard_state）
        class GuardState
        {
            public bool Busy;
            public int Fails;
            public bool RefreshNoted;
            public bool AutoSwitched;
            public bool ReviveBusy;
        }
        readonly GuardState _guard = new GuardState();

        public MainForm(JObject settings, string flag, string browserArgs, bool launchedGuess)
        {
            _settings = settings;
            _flag = flag;
            _browserArgs = browserArgs;
            _launchedGuess = launchedGuess;
            Text = "Muse " + App.Version;
            // 左上角图标：登录页那个胖乎乎的小人（base64 内嵌在 AppIcon.cs，免文件，自动更新也能带上）
            try
            {
                byte[] iconData = Convert.FromBase64String(AppIcon.IcoBase64);
                using (MemoryStream ms = new MemoryStream(iconData))
                {
                    Icon = new Icon(ms);
                }
            }
            catch { }
            Size = new Size(1280, 900);
            StartPosition = FormStartPosition.CenterScreen;

            _topPanel = new Panel();
            _topPanel.Dock = DockStyle.Top;
            _topPanel.Height = 38;
            _topPanel.BackColor = Color.FromArgb(199, 237, 204); // 豆沙绿护眼色
            // 账号条横向滚动容器：账号多了出横向滚动条，不再被顶出顶栏看不见
            _accHost = new Panel();
            _accHost.Dock = DockStyle.Fill;
            _accHost.AutoScroll = true;
            _accHost.BackColor = Color.FromArgb(199, 237, 204);
            _bar = new FlowLayoutPanel();
            _bar.AutoSize = true;
            _bar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _bar.WrapContents = false;
            _bar.Padding = new Padding(2, 2, 2, 2);
            _bar.BackColor = Color.FromArgb(199, 237, 204);
            _bar.Location = new Point(0, 0);
            _bar.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            _accHost.Controls.Add(_bar);
            // 左侧固定菜单按钮（记事本式下拉，用按钮 + 右键菜单实现，不用 MenuStrip：
            // MenuStrip 一 Dock=Left 就会被排成竖向，第二项会被 38px 高的顶栏裁掉看不见，
            // v17 的“帐号管理”就是这么丢的，实测 MenuStrip 宽只有 87px、第二项叠在第一项下面）
            _leftBar = new FlowLayoutPanel();
            _leftBar.Dock = DockStyle.Left;
            _leftBar.AutoSize = true;
            _leftBar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _leftBar.WrapContents = false;
            _leftBar.Padding = new Padding(2, 2, 2, 2);
            _leftBar.BackColor = Color.FromArgb(199, 237, 204);
            _cfgMenu = new ContextMenuStrip();
            _cfgMenu.Items.Add("代理设置", null, delegate { new ProxyDialog(this, _settings).ShowDialog(this); });
            _cfgMenu.Items.Add("检查更新", null, delegate { CheckUpdate(true); });
            _cfgMenu.Items.Add("出口自检", null, delegate { EgressCheck(true); });
            _cfgBtn = new Button();
            _cfgBtn.Text = "配置 ▾";
            _cfgBtn.AutoSize = true;
            _cfgBtn.Click += delegate { _cfgMenu.Show(_cfgBtn, new Point(0, _cfgBtn.Height)); };
            _accMenu = new ContextMenuStrip();
            _accMenu.Items.Add("添加帐号", null, delegate { AddAccount(); });
            _accMenu.Items.Add("删除当前帐号", null, delegate { DeleteCurrent(); });
            _accBtn = new Button();
            _accBtn.Text = "帐号管理 ▾";
            _accBtn.AutoSize = true;
            _accBtn.Click += delegate { _accMenu.Show(_accBtn, new Point(0, _accBtn.Height)); };
            _leftBar.Controls.Add(_cfgBtn);
            _leftBar.Controls.Add(_accBtn);
            // 右上角节点信息已取消：底栏状态条里已有节点 + 速率 + 时间，不再重复显示
            _nodeLabel = null;
            // Dock 顺序：先加 Fill，再加 Left
            _topPanel.Controls.Add(_accHost);
            _topPanel.Controls.Add(_leftBar);

            _host = new Panel();
            _host.Dock = DockStyle.Fill;
            // 左侧账号栏（v34）：账号卡片竖排 + 底部添加/删除，宽 196
            _sidePanel = new Panel();
            _sidePanel.Dock = DockStyle.Left;
            _sidePanel.Width = 196;
            _sidePanel.BackColor = Color.FromArgb(247, 247, 247);
            _sideCards = new FlowLayoutPanel();
            _sideCards.Dock = DockStyle.Fill;
            _sideCards.FlowDirection = FlowDirection.TopDown;
            _sideCards.WrapContents = false;
            _sideCards.AutoScroll = true;
            _sideCards.Padding = new Padding(10, 10, 0, 10);
            _sideCards.BackColor = Color.FromArgb(247, 247, 247);
            Panel sideBottom = new Panel();
            sideBottom.Dock = DockStyle.Bottom;
            sideBottom.Height = 46;
            sideBottom.BackColor = Color.FromArgb(247, 247, 247);
            Button addBtn = new Button();
            addBtn.Text = "＋ 添加账号";
            addBtn.SetBounds(10, 6, 84, 34);
            addBtn.Click += delegate { AddAccount(); };
            Button delBtn = new Button();
            delBtn.Text = "删除当前";
            delBtn.SetBounds(102, 6, 84, 34);
            delBtn.Click += delegate { DeleteCurrent(); };
            sideBottom.Controls.Add(addBtn);
            sideBottom.Controls.Add(delBtn);
            // 侧栏内 Dock 顺序：Fill 先加，Bottom 后加
            _sidePanel.Controls.Add(_sideCards);
            _sidePanel.Controls.Add(sideBottom);
            // 窗体级 Dock 顺序：Fill 必须先加，Left/Top/Bottom 后加，否则 Fill 会占满整个窗口、
            // 顶栏（38px）盖在网页上面，页面顶上一截（比如侧栏搜索框）就被盖住看不见，
            // v20 之前就是这么丢的，实测 _host 从 Y=0 开始、顶栏正好盖掉 38px。
            Controls.Add(_host);
            Controls.Add(_sidePanel);
            Controls.Add(_topPanel);

            _status = new StatusStrip();
            _statusLabel = new ToolStripStatusLabel("");
            _statusLabel.Spring = true;
            _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            _lineLabel = new ToolStripStatusLabel("—");
            _lineLabel.ToolTipText = "双击切到锁定地区内最快线路";
            // ToolStripItem 的 DoubleClick 默认不触发，必须显式开 DoubleClickEnabled
            // （v31 漏了这行，真机双击毫无反应）
            _lineLabel.DoubleClickEnabled = true;
            _lineLabel.DoubleClick += delegate { OptimizeLineManual(); };
            // 节点/出口标签限宽：长节点名 + IPv6 出口会把状态反馈（Spring）挤没，
            // 限宽 + 文字截断（SetLine/FinishEgress）给反馈留保底宽度
            _lineLabel.AutoSize = false;
            _lineLabel.Width = 240;
            _lineLabel.TextAlign = ContentAlignment.MiddleLeft;
            _egressLabel = new ToolStripStatusLabel("出口 —");
            _egressLabel.ToolTipText = "点击重新检测出口";
            _egressLabel.Click += delegate { EgressCheck(true); };
            _egressLabel.AutoSize = false;
            _egressLabel.Width = 340;
            _egressLabel.TextAlign = ContentAlignment.MiddleLeft;
            _speedLabel = new ToolStripStatusLabel("—");
            _clockLabel = new ToolStripStatusLabel("");
            _clockLabel.Font = new Font(_clockLabel.Font, FontStyle.Bold);
            _dlLabel = new ToolStripStatusLabel("");
            _dlLabel.Visible = false;
            _dlBar = new ToolStripProgressBar();
            _dlBar.Width = 180;
            _dlBar.Visible = false;
            _status.Items.Add(_statusLabel);
            _status.Items.Add(_lineLabel);
            _status.Items.Add(_egressLabel);
            _status.Items.Add(_speedLabel);
            _status.Items.Add(_clockLabel);
            _status.Items.Add(_dlLabel);
            _status.Items.Add(_dlBar);
            Controls.Add(_status);

            LoadAccounts();
            CleanupStartupCache();
            BuildBar();
            RestoreGeometry();
            FormClosing += delegate { SaveGeometry(); };

            // 最小化后藏到右下角托盘：点最小化按钮即隐藏窗口，双击托盘图标恢复
            _tray = new NotifyIcon();
            _tray.Icon = Icon ?? SystemIcons.Application;
            _tray.Text = "Muse";
            _tray.Visible = true;
            var trayMenu = new ContextMenuStrip();
            var showItem = new ToolStripMenuItem("显示窗口");
            showItem.Click += delegate { ShowFromTray(); };
            var exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += delegate { Close(); };
            trayMenu.Items.Add(showItem);
            trayMenu.Items.Add(exitItem);
            _tray.ContextMenuStrip = trayMenu;
            _tray.DoubleClick += delegate { ShowFromTray(); };
            Resize += delegate
            {
                if (WindowState == FormWindowState.Minimized)
                {
                    Hide();
                    if (!_trayHintShown)
                    {
                        _trayHintShown = true;
                        _tray.ShowBalloonTip(3000, "Muse", "已隐藏到右下角，双击托盘图标恢复。", ToolTipIcon.Info);
                    }
                }
            };
            FormClosing += delegate { try { _tray.Visible = false; _tray.Dispose(); } catch { } };
            // 退出/更新重启前把各账号浏览器干净关掉，Cookie 落盘，免得重启后掉登录
            FormClosing += delegate { FlushLoginState(); };
            Shown += delegate { CheckUpdate(false); };

            _clockTimer = new System.Windows.Forms.Timer();
            _clockTimer.Interval = 1000;
            _clockTimer.Tick += delegate { _clockLabel.Text = DateTime.Now.ToString("HH:mm:ss"); UpdateNodeLabel(); };
            _clockTimer.Start();
            _clockLabel.Text = DateTime.Now.ToString("HH:mm:ss");

            _nodeTimer = new System.Windows.Forms.Timer();
            _nodeTimer.Interval = 60000;
            _nodeTimer.Tick += delegate { CheckNodes(); };
            _nodeTimer.Start();
            App.OneShot(20000, delegate { CheckNodes(); });

            // 运行期间每 6 小时查一次更新（绕开“每天首次”的日期门）
            var updateTimer = new System.Windows.Forms.Timer();
            updateTimer.Interval = 6 * 60 * 60 * 1000;
            updateTimer.Tick += delegate { CheckUpdate(false, true); };
            updateTimer.Start();

            _lineTimer = new System.Windows.Forms.Timer();
            _lineTimer.Interval = 5000;
            _lineTimer.Tick += delegate { PollLine(); };
            _lineTimer.Start();
            App.OneShot(3000, delegate { PollLine(); });

            _guardTimer = new System.Windows.Forms.Timer();
            _guardTimer.Interval = 20000;
            _guardTimer.Tick += delegate { GuardTick(); };
            _guardTimer.Start();

            _spaceTimer = new System.Windows.Forms.Timer();
            _spaceTimer.Interval = 3600000;
            _spaceTimer.Tick += delegate { SpaceCheck(); };
            _spaceTimer.Start();
            SpaceCheck();

            _cacheTimer = new System.Windows.Forms.Timer();
            _cacheTimer.Interval = 6 * 3600000;
            _cacheTimer.Tick += delegate { CacheCheck(); };
            _cacheTimer.Start();

            // 每 30 分钟探一次锁定地区内最快节点并切过去（框死：只在锁定地区内找）
            _optTimer = new System.Windows.Forms.Timer();
            _optTimer.Interval = 30 * 60 * 1000;
            _optTimer.Tick += delegate { OptimizeLine(); };
            _optTimer.Start();

            // 额度：每 15 分钟静默同步全部账号（启动全量在 AfterShown， 切号刷当前号在 SwitchTo）
            _quotaTip = new ToolTip();
            _quotaTimer = new System.Windows.Forms.Timer();
            _quotaTimer.Interval = 15 * 60 * 1000;
            _quotaTimer.Tick += delegate { RefreshAllQuotas(); };
            _quotaTimer.Start();

            CheckAccountClash();
            Shown += delegate
            {
                // 锁了地区且走核心：先等核心起来、把线路恢复到锁定地区，再加载页面，
                // 免得更新重启后组选择落回「自动选择」、首屏就从别的地区出口出去。
                // 恢复失败/超时也照常开页面，PollLine 守卫会继续纠偏。
                if (App.CoreInUse && App.GetStr(_settings, "locked_region", "").Length > 0)
                {
                    Task.Run(delegate ()
                    {
                        int waited = 0;
                        while (!ProxyCore.CoreAlive() && waited < 20000)
                        {
                            Thread.Sleep(500);
                            waited += 500;
                        }
                        try { RestoreLockedLine(); } catch { }
                        BeginInvoke(new Action(delegate { AfterShown(); }));
                    });
                }
                else AfterShown();
            };
        }

        void AfterShown()
        {
            // 启动后查一次真实出口（走核心端口测），核心没起来就隔一会重试两次
            App.OneShot(8000, delegate { EgressCheck(false); });
            // 启动全量刷额度（等各账号视图预热出 Cookie 再取，取不到会自动重试几次）
            App.OneShot(12000, delegate { RefreshAllQuotas(); });
            SwitchTo(_accounts[0]);
            PrewarmNext(1);
            if (_launchedGuess)
            {
                Task.Run(delegate ()
                {
                    bool wasBlocked = App.ProxyBlocked;
                    Thread.Sleep(1500);
                    string nf = ProxyDetect.DetectProxyFlag(_settings);
                    App.Set(_settings, "last_flag", nf);
                    App.Set(_settings, "last_desc", App.LastProxyDesc);
                    App.SaveSettings(_settings);
                    if (wasBlocked && nf != _flag && !nf.Contains("127.0.0.1:9"))
                    {
                        BeginInvoke(new Action(delegate { Revive(); }));
                    }
                });
            }
            Task.Run(delegate () { TrafficWorker(); });
        }

        // 跨线程调 UI 的样板：已在 UI 线程直接跑，否则抛回 UI 线程；窗口已释放就静默丢掉
        void Ui(Action a)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(a); return; }
            a();
        }

        void ShowStatus(string text, int ms)
        {
            int seq = System.Threading.Interlocked.Increment(ref _statusSeq);
            Ui(delegate { _statusLabel.Text = text; });
            if (ms > 0)
            {
                // 清理定时器必须建在 UI 线程：WinForms Timer 靠消息泵驱动，
                // 后台线程（CheckNodes/PollLine/GuardTick/CacheCheck 的 Task.Run）
                // 没有消息泵，建在那里的 Timer 永远不 Tick，消息就一直赖着不消失。
                // 用 Ui() 把建 Timer 这一步也抛回 UI 线程；Ui() 按调用顺序排队，
                // 所以先设文字、后建 Timer，顺序不会乱。
                Ui(delegate
                {
                    App.OneShot(ms, delegate
                    {
                        Ui(delegate { if (_statusSeq == seq) _statusLabel.Text = ""; });
                    });
                });
            }
        }

        void SetLine(string text)
        {
            // 长节点名截断保尾（延迟在尾巴上），免得挤掉状态反馈
            if (text != null && text.Length > 34)
                text = text.Substring(0, 20) + "…" + text.Substring(text.Length - 13);
            Ui(delegate { _lineLabel.Text = text; });
        }

        // 右上角：当前节点 + 速率 + 时间（和底栏同一份数据）
        void UpdateNodeLabel()
        {
            Ui(delegate
            {
                if (_nodeLabel == null) return;
                _nodeLabel.Text = _lineLabel.Text + "  " + _speedLabel.Text + "  " + _clockLabel.Text;
            });
        }

        // ---------- 账号 ----------
        void LoadAccounts()
        {
            bool healthy = true;
            try
            {
                string p = App.AccountsPath();
                if (File.Exists(p))
                {
                    JArray arr = JArray.Parse(File.ReadAllText(p, Encoding.UTF8));
                    foreach (JToken t in arr)
                    {
                        if (t.Type != JTokenType.String) continue;
                        string n = ((string)t).Trim();
                        if (n.Length == 0 || n == "." || n == ".." || n == "代理核心") continue;
                        if (n.IndexOfAny(new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0) continue;
                        _accounts.Add(n);
                    }
                    if (_accounts.Count == 0) healthy = false;
                }
            }
            catch { healthy = false; }
            if (_accounts.Count == 0) { _accounts.Add("账号1"); healthy = false; }
            SaveAccounts();
            if (healthy)
            {
                try
                {
                    foreach (string d in Directory.GetDirectories(App.DataRoot()))
                    {
                        string name = Path.GetFileName(d);
                        if (!_accounts.Contains(name) && name != "代理核心")
                        {
                            try { Directory.Delete(d, true); } catch { }
                        }
                    }
                }
                catch { }
            }
        }

        void SaveAccounts()
        {
            var arr = new JArray();
            foreach (string n in _accounts) arr.Add(n);
            string tmp = App.AccountsPath() + ".tmp";
            File.WriteAllText(tmp, arr.ToString(Newtonsoft.Json.Formatting.None), new UTF8Encoding(false));
            if (File.Exists(App.AccountsPath())) File.Delete(App.AccountsPath());
            File.Move(tmp, App.AccountsPath());
        }

        void CleanupStartupCache()
        {
            foreach (string n in _accounts)
            {
                string cdir = Path.Combine(App.DataRoot(), n, "缓存");
                try
                {
                    if (Directory.Exists(cdir) && App.DirSize(cdir) > App.CacheLimit)
                        Directory.Delete(cdir, true);
                }
                catch { }
            }
        }

        void CheckAccountClash()
        {
            var seen = new Dictionary<string, string>();
            foreach (string n in _accounts)
            {
                string key = Path.Combine(App.DataRoot(), n, "存储").ToLowerInvariant();
                string prev;
                if (seen.TryGetValue(key, out prev))
                {
                    MessageBox.Show("「" + prev + "」和「" + n + "」的数据文件夹是同一个，登录会串号！请删掉其中一个账号、换个名字重加。",
                        "账号数据撞车", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                seen[key] = n;
            }
        }

        void BuildBar()
        {
            _bar.Controls.Clear();
            // 顶栏只剩关闭/刷新/主页 + 左侧配置/帐号管理下拉；账号切换在左侧账号栏（v34）
            // “✕ 关闭”：关掉当前页回到上一个页面（比如 Meta 账户页 → 回 muse.ai），
            // 没上一个页面时回主页；代替关整个程序的右上角 X。
            AddBarButton("✕ 关闭", delegate
            {
                WebView2 v = CurrentView();
                if (v == null) return;
                try
                {
                    if (v.CanGoBack) v.GoBack();
                    else v.Source = new Uri("https://muse.ai");
                }
                catch { }
            });
            AddBarButton("刷新", delegate { WebView2 v = CurrentView(); if (v != null) v.Reload(); });
            AddBarButton("主页", delegate { WebView2 v = CurrentView(); if (v != null) v.Source = new Uri("https://muse.ai"); });
            AddBarButton("群聊", delegate { OpenGroupChat(); });
            BuildSideBar();
            UpdateLineLabel();
        }

        // 左侧账号栏：每账号一张卡（名称 + 剩余额度 + 额度条 + 套餐/重置），点卡片切换
        void BuildSideBar()
        {
            _sideCards.Controls.Clear();
            _accCards.Clear();
            foreach (string name in _accounts)
            {
                string n = name;
                var card = new AccCard();
                card.Root = new Panel();
                card.Root.Size = new Size(176, 78);
                card.Root.Margin = new Padding(0, 0, 0, 10);
                card.Root.BackColor = Color.White;
                card.Root.Cursor = Cursors.Hand;
                card.Root.Paint += delegate (object s, PaintEventArgs e)
                {
                    bool cur = n == _currentAccount;
                    using (var pen = new Pen(cur ? Color.FromArgb(0, 120, 215)
                        : Color.FromArgb(205, 205, 205), cur ? 2f : 1f))
                    {
                        e.Graphics.DrawRectangle(pen, 0, 0,
                            card.Root.Width - 1, card.Root.Height - 1);
                    }
                };
                card.Name = new Label();
                card.Name.Text = DisplayName(n);
                card.Name.AutoSize = true;
                card.Name.Location = new Point(12, 10);
                card.Name.Font = new Font(Font, FontStyle.Regular);
                card.Pct = new Label();
                card.Pct.AutoSize = true;
                card.Pct.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                card.Pct.Location = new Point(110, 10);
                card.Pct.Font = new Font(Font, FontStyle.Bold);
                card.BarBg = new Panel();
                card.BarBg.SetBounds(12, 40, 152, 7);
                card.BarBg.BackColor = Color.FromArgb(225, 225, 225);
                card.BarFill = new Panel();
                card.BarFill.SetBounds(0, 0, 0, 7);
                card.BarFill.BackColor = Color.FromArgb(0, 120, 215);
                card.BarBg.Controls.Add(card.BarFill);
                card.Sub = new Label();
                card.Sub.AutoSize = false;
                card.Sub.SetBounds(12, 54, 152, 16);
                card.Sub.ForeColor = Color.FromArgb(110, 110, 110);
                card.Sub.Font = new Font(Font.FontFamily, 8.25f);
                EventHandler click = delegate { SwitchTo(n); };
                card.Root.Click += click;
                card.Name.Click += click;
                card.Pct.Click += click;
                card.BarBg.Click += click;
                card.BarFill.Click += click;
                card.Sub.Click += click;
                // 右键菜单：改名 / 上移 / 下移（v36）
                var menu = new ContextMenuStrip();
                var miRename = new ToolStripMenuItem("改名");
                miRename.Click += delegate { RenameAccount(n); };
                var miUp = new ToolStripMenuItem("上移");
                miUp.Click += delegate { MoveAccount(n, -1); };
                var miDown = new ToolStripMenuItem("下移");
                miDown.Click += delegate { MoveAccount(n, 1); };
                menu.Items.Add(miRename);
                menu.Items.Add(miUp);
                menu.Items.Add(miDown);
                menu.Opening += delegate
                {
                    int idx = _accounts.IndexOf(n);
                    miUp.Enabled = idx > 0;
                    miDown.Enabled = idx >= 0 && idx < _accounts.Count - 1;
                };
                card.Root.ContextMenuStrip = menu;
                card.Name.ContextMenuStrip = menu;
                card.Pct.ContextMenuStrip = menu;
                card.BarBg.ContextMenuStrip = menu;
                card.Sub.ContextMenuStrip = menu;
                card.Root.Controls.Add(card.Name);
                card.Root.Controls.Add(card.Pct);
                card.Root.Controls.Add(card.BarBg);
                card.Root.Controls.Add(card.Sub);
                _sideCards.Controls.Add(card.Root);
                _accCards[n] = card;
                UpdateQuotaCard(n);
            }
        }

        // 显示名（v36 改名）：只改显示，数据目录（登录态）不动，映射存 settings
        internal string DisplayName(string account)
        {
            JObject names = _settings["account_names"] as JObject;
            if (names != null)
            {
                JToken t = names[account];
                if (t != null && t.Type == JTokenType.String)
                {
                    string s = ((string)t).Trim();
                    if (s.Length > 0) return s;
                }
            }
            return account;
        }

        // 群聊（v42 增量模块）：以下为群聊窗口用的只读/设置接口，不动现有逻辑
        GroupChatForm _groupChat;

        void OpenGroupChat()
        {
            if (_groupChat == null || _groupChat.IsDisposed)
                _groupChat = new GroupChatForm(this);
            _groupChat.Show();
            _groupChat.BringToFront();
        }

        internal List<string> GroupAccounts()
        {
            return new List<string>(_accounts);
        }

        internal int GroupQuotaRemaining(string account)
        {
            QuotaInfo info;
            if (_quotas.TryGetValue(account, out info) && info != null && info.Error == null)
            {
                if (info.Unlimited) return 101;
                if (info.Remaining.HasValue) return info.Remaining.Value;
            }
            return -1;
        }

        internal string GroupRole(string account)
        {
            JObject roles = _settings["group_roles"] as JObject;
            if (roles == null) return "";
            JToken t = roles[account];
            return t != null && t.Type == JTokenType.String ? (string)t : "";
        }

        internal void SetGroupRole(string account, string role)
        {
            JObject roles = _settings["group_roles"] as JObject;
            if (roles == null)
            {
                roles = new JObject();
                _settings["group_roles"] = roles;
            }
            if (string.IsNullOrEmpty(role)) roles.Remove(account);
            else roles[account] = role;
            App.SaveSettings(_settings);
        }

        internal bool GroupRolesEnabled
        {
            get
            {
                JToken t = _settings["group_roles_enabled"];
                return t != null && t.Type == JTokenType.Boolean && (bool)t;
            }
            set
            {
                _settings["group_roles_enabled"] = value;
                App.SaveSettings(_settings);
            }
        }

        // 群聊工位视图与主视图共用同一账号环境（同一登录态、同一代理参数）
        internal async void GroupEnsureEnv(string account,
            Action<CoreWebView2Environment> done)
        {
            CoreWebView2Environment env;
            if (_envs.TryGetValue(account, out env) && env != null)
            {
                done(env);
                return;
            }
            try
            {
                string folder = Path.Combine(App.DataRoot(), account);
                Directory.CreateDirectory(folder);
                var opts = new CoreWebView2EnvironmentOptions(_browserArgs);
                env = await CoreWebView2Environment.CreateAsync(null, folder, opts);
                _envs[account] = env;
                done(env);
            }
            catch
            {
                done(null);
            }
        }

        internal bool RenameAccountCore(string account, string newName)
        {
            if (account == null || newName == null) return false;
            newName = newName.Trim();
            if (newName.Length == 0 || newName.Length > 20) return false;
            foreach (string other in _accounts)
            {
                if (other != account && DisplayName(other) == newName) return false;
            }
            JObject names = _settings["account_names"] as JObject;
            if (names == null)
            {
                names = new JObject();
                _settings["account_names"] = names;
            }
            if (newName == account) names.Remove(account);
            else names[account] = newName;
            App.SaveSettings(_settings);
            AccCard card;
            if (_accCards.TryGetValue(account, out card))
                card.Name.Text = DisplayName(account);
            if (_currentAccount == account) Text = "Muse - " + DisplayName(account);
            UpdateQuotaCard(account);
            return true;
        }

        void RenameAccount(string account)
        {
            string name = Prompt("账号改名",
                "给账号「" + DisplayName(account) + "」起个新名字（只改显示，登录态不动）：",
                DisplayName(account));
            if (name == null) return;
            if (!RenameAccountCore(account, name))
                ShowStatus("改名没成：名字为空、太长（>20字）或和别的账号重名", 8000);
        }

        internal bool MoveAccountCore(string account, int delta)
        {
            int idx = _accounts.IndexOf(account);
            int target = idx + delta;
            if (idx < 0 || target < 0 || target >= _accounts.Count) return false;
            string tmp = _accounts[target];
            _accounts[target] = _accounts[idx];
            _accounts[idx] = tmp;
            SaveAccounts();   // 顺序落盘 账号列表.json，重启保持
            return true;
        }

        void MoveAccount(string account, int delta)
        {
            if (!MoveAccountCore(account, delta)) return;
            BuildSideBar();
            RefreshCardHighlight();
        }

        void RefreshCardHighlight()
        {
            foreach (KeyValuePair<string, AccCard> kv in _accCards)
            {
                bool cur = kv.Key == _currentAccount;
                kv.Value.Name.Font = new Font(kv.Value.Name.Font,
                    cur ? FontStyle.Bold : FontStyle.Regular);
                kv.Value.Root.BackColor = cur
                    ? Color.FromArgb(232, 242, 252) : Color.White;
                kv.Value.Root.Invalidate();
            }
        }

        Button AddBarButton(string text, Action onClick)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.Click += delegate { onClick(); };
            _bar.Controls.Add(b);
            return b;
        }

        void UpdateLineLabel()
        {
            string desc = App.LastProxyDesc;
            string shortText;
            if (App.CoreInUse) shortText = "内置代理";
            else
            {
                Match m = Regex.Match(desc, @"\d+\.\d+\.\d+\.\d+:\d+");
                if (m.Success) shortText = m.Value;
                else if (desc.Contains("PAC")) shortText = "PAC";
                else if (desc.Contains("拦截") || desc.Contains("不通")) shortText = "无代理";
                else shortText = "—";
            }
            _lineLabel.Text = shortText;
        }

        void AddAccount()
        {
            string name = Prompt("添加账号", "给新账号起个名字：");
            if (name == null) return;
            name = name.Trim();
            if (name.Length == 0) return;
            if (name == "." || name == ".." || name == "代理核心"
                || name.EndsWith(" ") || name.EndsWith(".")
                || new string[] { "CON", "PRN", "AUX", "NUL" }.Contains(name.ToUpperInvariant())
                || (name.Length == 4 && (name.Substring(0, 3).ToUpperInvariant() == "COM"
                    || name.Substring(0, 3).ToUpperInvariant() == "LPT") && char.IsDigit(name[3])))
            {
                MessageBox.Show("这个名字和系统/程序保留的名字撞了，换一个。", "名字不合法",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (name.IndexOfAny(new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
            {
                MessageBox.Show("名字里不能有 \\ / : * ? \" < > | 这些符号。", "名字不合法",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_accounts.Any(delegate (string n) { return n.ToLowerInvariant() == name.ToLowerInvariant(); }))
            {
                MessageBox.Show("已经有叫这个名字的账号了（大小写不同的也算同一个，文件夹会撞车串号）。", "已存在",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _accounts.Add(name);
            SaveAccounts();
            BuildBar();
            SwitchTo(name);
        }

        void DeleteCurrent()
        {
            if (_currentAccount == null) return;
            string cur = _currentAccount;
            if (_accounts.Count <= 1)
            {
                MessageBox.Show("至少要留一个账号。", "删不了", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (MessageBox.Show("确定删除「" + cur + "」吗？它的登录和数据会被清掉。", "删除账号",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _accounts.Remove(cur);
            SaveAccounts();
            WebView2 v;
            if (_views.TryGetValue(cur, out v))
            {
                _views.Remove(cur);
                _host.Controls.Remove(v);
                v.Dispose();
            }
            _envs.Remove(cur);
            string folder = Path.Combine(App.DataRoot(), cur);
            Task.Run(delegate ()
            {
                Thread.Sleep(800);
                try { Directory.Delete(folder, true); } catch { }
            });
            BuildBar();
            SwitchTo(_accounts[0]);
        }

        internal static string Prompt(string title, string label)
        {
            return Prompt(title, label, "");
        }

        internal static string Prompt(string title, string label, string initial)
        {
            using (Form f = new Form())
            {
                f.Text = title;
                f.Width = 360;
                f.Height = 150;
                f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false;
                f.MinimizeBox = false;
                Label l = new Label();
                l.Text = label;
                l.Left = 12; l.Top = 12; l.Width = 320;
                TextBox t = new TextBox();
                t.Left = 12; t.Top = 38; t.Width = 320;
                t.Text = initial ?? "";
                t.SelectAll();
                Button ok = new Button();
                ok.Text = "确定";
                ok.DialogResult = DialogResult.OK;
                ok.Left = 160; ok.Top = 75; ok.Width = 75;
                Button cancel = new Button();
                cancel.Text = "取消";
                cancel.DialogResult = DialogResult.Cancel;
                cancel.Left = 245; cancel.Top = 75; cancel.Width = 75;
                f.Controls.Add(l);
                f.Controls.Add(t);
                f.Controls.Add(ok);
                f.Controls.Add(cancel);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                return f.ShowDialog() == DialogResult.OK ? t.Text : null;
            }
        }

        void RestoreGeometry()
        {
            try
            {
                string g = App.GetStr(_settings, "geometry", "");
                if (g.Length == 0) return;
                string[] p = g.Split(',');
                if (p.Length < 4) return;
                int x, y, w, h;
                if (int.TryParse(p[0], out x) && int.TryParse(p[1], out y)
                    && int.TryParse(p[2], out w) && int.TryParse(p[3], out h))
                {
                    Location = new Point(x, y);
                    Size = new Size(Math.Max(400, w), Math.Max(300, h));
                    if (p.Length >= 5 && p[4] == "max") WindowState = FormWindowState.Maximized;
                }
            }
            catch { }
        }

        void SaveGeometry()
        {
            try
            {
                string g;
                if (WindowState == FormWindowState.Maximized)
                    g = RestoreBounds.X + "," + RestoreBounds.Y + "," + RestoreBounds.Width + "," + RestoreBounds.Height + ",max";
                else if (WindowState == FormWindowState.Minimized)
                    g = RestoreBounds.X + "," + RestoreBounds.Y + "," + RestoreBounds.Width + "," + RestoreBounds.Height + ",normal";
                else
                    g = Location.X + "," + Location.Y + "," + Size.Width + "," + Size.Height + ",normal";
                App.Set(_settings, "geometry", g);
                App.SaveSettings(_settings);
            }
            catch { }
        }

        void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        // 自动更新：每天首次启动时静默查一次；运行期间每 6 小时再查一次；点“检查更新”按钮随时手动查
        bool _updateCheckRunning = false;

        void CheckUpdate(bool manual) { CheckUpdate(manual, false); }

        void CheckUpdate(bool manual, bool bypassDailyGate)
        {
            if (_updateCheckRunning) return;
            try
            {
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                if (!manual && !bypassDailyGate && App.GetStr(_settings, "update_last_check", "") == today) return;
                App.Set(_settings, "update_last_check", today);
                App.SaveSettings(_settings);
            }
            catch { }
            _updateCheckRunning = true;
            Task.Run(delegate ()
            {
                try
                {
                    JObject v = UpdateCheck.FetchVersion();
                    string ver = (string)v["version"] ?? "";
                    string notes = (string)v["notes"] ?? "";
                    if (ver.Length == 0) { if (manual) ShowUpdateMsg("没有取到更新信息。"); return; }
                    if (UpdateCheck.IsNewer(ver, App.Version))
                    {
                        BeginInvoke(new Action(delegate
                        {
                            // 提示框 10 秒无操作自动取消，不强制更新
                            using (UpdatePromptForm f = new UpdatePromptForm(ver, notes))
                            {
                                if (f.ShowDialog(this) == DialogResult.OK)
                                    DownloadAndInstallUpdate(ver);
                            }
                        }));
                    }
                    else if (manual)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            MessageBox.Show(this, "已经是最新版本（" + App.Version + "）。", "检查更新",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }));
                    }
                }
                catch (Exception ex)
                {
                    if (manual) ShowUpdateMsg("检查更新失败：" + ex.Message);
                }
                finally { _updateCheckRunning = false; }
            });
        }

        void ShowUpdateMsg(string msg)
        {
            try { BeginInvoke(new Action(delegate { MessageBox.Show(this, msg, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning); })); } catch { }
        }

        // 拉源码包 -> 补 res 文件 -> 本地 build.bat 编译 -> 更新器替换并重启
        void DownloadAndInstallUpdate(string ver)
        {
            ShowStatus("正在下载新版本 " + ver + " 的源码包，请稍候…", 0);
            Task.Run(delegate ()
            {
                // 每个版本用独立临时目录，旧目录被占住也挡不住新更新；旧目录只尽力清，清不掉就留着
                string tmp = Path.Combine(Path.GetTempPath(), "MuseUpdate-" + ver);
                try
                {
                    try
                    {
                        foreach (string d in Directory.GetDirectories(Path.GetTempPath(), "MuseUpdate*"))
                        {
                            if (string.Equals(d, tmp, StringComparison.OrdinalIgnoreCase)) continue;
                            try { Directory.Delete(d, true); } catch { }
                        }
                    }
                    catch { }
                    Directory.CreateDirectory(tmp);
                    string zip = Path.Combine(tmp, "source.zip");
                    UpdateCheck.DownloadFile(App.UpdateSourceZip, zip);
                    UpdateCheck.ExtractZip(zip, tmp);
                    string buildDir = null;
                    foreach (string d in Directory.GetDirectories(tmp))
                    {
                        if (File.Exists(Path.Combine(d, "build.bat"))) { buildDir = d; break; }
                    }
                    if (buildDir == null) throw new Exception("更新包里没有找到 build.bat");
                    // 编译要内嵌 mihomo.exe / geoip.metadb / geosite.dat / geoip.dat：先从本机安装目录补一份
                    string resDst = Path.Combine(buildDir, "res");
                    string resSrc = Path.Combine(UpdateCheck.AppRoot(), "res");
                    if (Directory.Exists(resSrc)) UpdateCheck.CopyDir(resSrc, resDst);
                    else
                    {
                        Directory.CreateDirectory(resDst);
                        string core = App.CoreDir();
                        if (File.Exists(Path.Combine(core, "mihomo.exe")))
                            File.Copy(Path.Combine(core, "mihomo.exe"), Path.Combine(resDst, "mihomo.exe"), true);
                        if (File.Exists(Path.Combine(core, "geoip.metadb")))
                            File.Copy(Path.Combine(core, "geoip.metadb"), Path.Combine(resDst, "geoip.metadb"), true);
                        if (File.Exists(Path.Combine(core, "geosite.dat")))
                            File.Copy(Path.Combine(core, "geosite.dat"), Path.Combine(resDst, "geosite.dat"), true);
                        if (File.Exists(Path.Combine(core, "geoip.dat")))
                            File.Copy(Path.Combine(core, "geoip.dat"), Path.Combine(resDst, "geoip.dat"), true);
                    }
                    if (!File.Exists(Path.Combine(resDst, "mihomo.exe")))
                        throw new Exception("本机找不到 mihomo.exe（res/ 和 Muse数据/代理核心/ 里都没有），没法编译，先从完整安装包里拷一份 res 文件夹再更新");
                    // 编译还要 lib/ 里的 5 个 DLL：同样从本机安装目录补一份
                    string libSrc = Path.Combine(UpdateCheck.AppRoot(), "lib");
                    string libDst = Path.Combine(buildDir, "lib");
                    if (Directory.Exists(libSrc)) UpdateCheck.CopyDir(libSrc, libDst);
                    BeginInvoke(new Action(delegate { ShowStatus("源码已下好，正在编译新版本，请稍候…", 0); }));
                    var psi = new ProcessStartInfo("cmd.exe", "/c \"build.bat > build_stdout.log 2>&1 < nul\"");
                    psi.WorkingDirectory = buildDir;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    var p = Process.Start(psi);
                    p.WaitForExit();
                    string exe = Path.Combine(buildDir, "bin", "Muse.exe");
                    if (!File.Exists(exe) || new FileInfo(exe).Length < 10000000)
                    {
                        string log = "";
                        try { log = File.ReadAllText(Path.Combine(buildDir, "build.log")); } catch { }
                        if (log.Length > 600) log = log.Substring(0, 600) + "…";
                        throw new Exception("编译失败，新版本没有编出来，旧版本没动。\r\n" + log);
                    }
                    string bat = Path.Combine(buildDir, "update.bat");
                    File.WriteAllText(bat, UpdateCheck.UpdateBatText(), new ASCIIEncoding());
                    BeginInvoke(new Action(delegate
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(bat,
                                "\"" + UpdateCheck.AppRoot() + "\" \"" + buildDir + "\"") { UseShellExecute = true, WorkingDirectory = buildDir });
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(this, "启动更新程序失败：" + ex.Message, "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                        Application.Exit();
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(delegate
                    {
                        ShowStatus("更新失败：" + ex.Message, 12000);
                        MessageBox.Show(this, "更新失败：" + ex.Message, "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }));
                }
            });
        }

        public void RestartApp()
        {
            try { ProxyCore.StopCore(); } catch { }
            try
            {
                Process.Start(Application.ExecutablePath);
            }
            catch (Exception ex)
            {
                MessageBox.Show("重启失败：" + ex.Message, "Muse", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Application.Exit();
        }

        void Revive()
        {
            ShowStatus("网络已恢复可用，正在重启切换过去", 8000);
            RestartApp();
        }

        WebView2 CurrentView()
        {
            if (_currentAccount == null) return null;
            WebView2 v;
            _views.TryGetValue(_currentAccount, out v);
            return v;
        }

        // 供弹窗调用：把链接在当前账号窗口打开
        public void NavigateCurrent(string url)
        {
            Ui(delegate
            {
                try
                {
                    WebView2 v = CurrentView();
                    if (v != null) v.Source = new Uri(url);
                }
                catch { }
            });
        }

        // 供选线路对话框调用：切完节点后刷新顶栏线路显示
        public void OnNodePicked(string choice)
        {
            Ui(delegate
            {
                SetLine(choice);
                _fail.N = 0;
                _fail.Alerted = false;
            });
        }

        // ---------- WebView2 视图 ----------
        public void SwitchTo(string name)
        {
            if (!_views.ContainsKey(name)) CreateViewAsync(name);
            foreach (KeyValuePair<string, WebView2> kv in _views)
                if (kv.Value != null) kv.Value.Visible = kv.Key == name;
            _currentAccount = name;
            foreach (KeyValuePair<string, AccCard> kv in _accCards)
            {
                bool cur = kv.Key == name;
                kv.Value.Name.Font = new Font(kv.Value.Name.Font,
                    cur ? FontStyle.Bold : FontStyle.Regular);
                kv.Value.Root.BackColor = cur
                    ? Color.FromArgb(232, 242, 252) : Color.White;
                kv.Value.Root.Invalidate();
            }
            Text = "Muse - " + DisplayName(name);
            RefreshQuota(name, false);   // 切号刷当前号额度（新鲜/刚试过会自动跳过）
        }

        async void CreateViewAsync(string name)
        {
            string folder = Path.Combine(App.DataRoot(), name);
            Directory.CreateDirectory(folder);
            var view = new WebView2();
            view.Dock = DockStyle.Fill;
            view.Visible = false;
            _host.Controls.Add(view);
            _views[name] = view;
            var ls = new LoadState();
            ls.Account = name;
            _loadStates[view] = ls;
            try
            {
                var opts = new CoreWebView2EnvironmentOptions(_browserArgs);
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, folder, opts);
                _envs[name] = env;
                await view.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                MessageBox.Show("浏览器内核初始化失败（需要安装 WebView2 Runtime，一般随 Edge 自带）：\r\n" + ex.Message,
                    "Muse", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            CoreWebView2 core = view.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = true;
            core.Settings.IsZoomControlEnabled = true;
            WireView(view, core, ls);
            view.Visible = name == _currentAccount;
            core.Navigate("https://muse.ai");
        }

        void WireView(WebView2 view, CoreWebView2 core, LoadState ls)
        {
            core.NavigationStarting += delegate (object s, CoreWebView2NavigationStartingEventArgs e)
            {
                ls.Since = DateTime.Now;
            };
            core.NavigationCompleted += delegate (object s, CoreWebView2NavigationCompletedEventArgs e)
            {
                ls.Since = DateTime.MinValue;
                try
                {
                    Uri u = view.Source;
                    if (u == null) return;
                    bool isLogin = u.AbsolutePath.Contains("/login") || u.AbsolutePath.Contains("/auth")
                        || u.AbsolutePath.Contains("/sign-in") || u.AbsolutePath.Contains("/signin");
                    if (e.IsSuccess && u.Host.EndsWith("muse.ai") && !isLogin)
                    {
                        if (!ls.WasIn)
                        {
                            TouchCookies(core);   // 刚登录进来，读一次 Cookie 促使写盘
                            string acc = ls.Account;
                            App.OneShot(3000, delegate { RefreshQuota(acc, true); });
                        }
                        ls.WasIn = true;
                        ls.DropNoted = false;
                    }
                    if (isLogin && ls.WasIn && !ls.DropNoted)
                    {
                        ls.DropNoted = true;
                        ShowStatus("账号「" + DisplayName(ls.Account) + "」的登录掉了（可能在别处登了同一个号被顶，或登录过期），切过去重新登录即可", 20000);
                    }
                }
                catch { }
                if (e.IsSuccess) { ls.Retries = 0; return; }
                if (ls.Retries < 2)
                {
                    ls.Retries++;
                    App.OneShot(3000, delegate { try { view.Reload(); } catch { } });
                    return;
                }
                ls.Retries = 0;
                if (App.CoreInUse)
                    ShowStatus("页面多次加载失败，已停止自动重试，可点刷新再试", 12000);
                else if (App.ProxyBlocked)
                    ShowStatus("页面加载失败：当前没有可用代理，先把代理设置弄好", 12000);
                else if (!_loadPromptDone && CurrentView() == view)
                {
                    _loadPromptDone = true;
                    if (MessageBox.Show("多次加载失败，可能是代理失效了。要重启程序重新检测吗？", "页面加载失败",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        RestartApp();
                }
            };
            // 新窗口（比如设置里的“Meta 账户”）在程序内开独立小窗口：与当前账号共用同一环境，
            // 登录态带过去不用重新登录；小窗口自带标题栏关闭 X，主窗口留在 muse 对话框不动。
            // 必须用 GetDeferral 等视图初始化完再交给 e.NewWindow：v18 没等初始化完就交，
            // 交过去是空的，请求漏到系统浏览器、主窗口也多打开一份。
            core.NewWindowRequested += async delegate (object s, CoreWebView2NewWindowRequestedEventArgs e)
            {
                CoreWebView2Deferral def = null;
                try
                {
                    Uri u = string.IsNullOrEmpty(e.Uri) ? null : new Uri(e.Uri);
                    if (u == null || (u.Scheme != "http" && u.Scheme != "https")) { e.Handled = true; return; }
                    def = e.GetDeferral();
                    var popup = new PopupForm(this, _envs[ls.Account], null);
                    await popup.View.EnsureCoreWebView2Async(_envs[ls.Account]);
                    e.NewWindow = popup.View.CoreWebView2;
                    e.Handled = true;
                    popup.Show(this);
                }
                catch { e.Handled = false; }
                finally { if (def != null) def.Complete(); }
            };
            core.DownloadStarting += delegate (object s, CoreWebView2DownloadStartingEventArgs e)
            {
                try
                {
                    string uri = e.DownloadOperation.Uri;
                    if (uri.StartsWith("http://") || uri.StartsWith("https://"))
                    {
                        e.Cancel = true;
                        _recentDownloads.Add(uri);
                        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
                        ShowStatus("已拉起本地浏览器打开", 15000);
                    }
                    else if (uri.StartsWith("blob:") || uri.StartsWith("data:"))
                    {
                        string fname = "";
                        try
                        {
                            string p = new Uri(uri).AbsolutePath;
                            fname = Path.GetFileName(p);
                        }
                        catch { }
                        if (fname.Length == 0) fname = "下载_" + DateTime.Now.ToString("HHmmss");
                        string dlDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                        Directory.CreateDirectory(dlDir);
                        using (var sfd = new SaveFileDialog())
                        {
                            sfd.Title = "保存文件";
                            sfd.FileName = Path.Combine(dlDir, fname);
                            if (sfd.ShowDialog(this) != DialogResult.OK)
                            {
                                e.Cancel = true;
                                ShowStatus("已取消保存", 8000);
                                return;
                            }
                            e.ResultFilePath = sfd.FileName;
                        }
                        TrackDownload(e.DownloadOperation, Path.GetFileName(e.ResultFilePath));
                    }
                    else
                    {
                        e.Cancel = true;
                        ShowStatus("账号「" + ls.Account + "」这个文件是网页内生成的，没法转交本地浏览器", 12000);
                    }
                }
                catch (Exception ex) { App.LogException(ex); }
            };
            core.PermissionRequested += delegate (object s, CoreWebView2PermissionRequestedEventArgs e)
            {
                if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead)
                    e.State = CoreWebView2PermissionState.Allow;
            };
            var crashHits = new List<DateTime>();
            core.ProcessFailed += delegate (object s, CoreWebView2ProcessFailedEventArgs e)
            {
                try
                {
                    DateTime now = DateTime.Now;
                    crashHits.RemoveAll(delegate (DateTime t) { return (now - t).TotalSeconds >= 60; });
                    crashHits.Add(now);
                    if (crashHits.Count <= 3)
                    {
                        App.OneShot(1000, delegate { try { view.Reload(); } catch { } });
                    }
                }
                catch { }
            };
            core.ContextMenuRequested += delegate (object s, CoreWebView2ContextMenuRequestedEventArgs e)
            {
                try
                {
                    var menu = new ContextMenuStrip();
                    CoreWebView2ContextMenuTarget target = e.ContextMenuTarget;
                    bool hasLink = target != null && target.LinkUri != null && target.LinkUri.Length > 0;
                    bool isImage = target != null && target.Kind == CoreWebView2ContextMenuTargetKind.Image;
                    bool hasSel = target != null && target.HasSelection;
                    bool editable = target != null && target.IsEditable;
                    if (hasLink)
                    {
                        string link = target.LinkUri;
                        menu.Items.Add("打开链接", null, delegate { view.Source = new Uri(link); });
                        menu.Items.Add("复制链接地址", null, delegate { Clipboard.SetText(link); });
                        menu.Items.Add(new ToolStripSeparator());
                    }
                    if (isImage)
                    {
                        string img = target.LinkUri ?? "";
                        menu.Items.Add("复制图片地址", null, delegate { if (img.Length > 0) Clipboard.SetText(img); });
                        menu.Items.Add(new ToolStripSeparator());
                    }
                    if (editable)
                    {
                        menu.Items.Add("剪切", null, delegate { core.ExecuteScriptAsync("document.execCommand('cut')"); });
                        menu.Items.Add("复制", null, delegate { core.ExecuteScriptAsync("document.execCommand('copy')"); });
                        menu.Items.Add("粘贴", null, delegate { core.ExecuteScriptAsync("document.execCommand('paste')"); });
                        menu.Items.Add(new ToolStripSeparator());
                        menu.Items.Add("全选", null, delegate { core.ExecuteScriptAsync("document.execCommand('selectAll')"); });
                    }
                    else if (hasSel)
                    {
                        menu.Items.Add("复制", null, delegate { core.ExecuteScriptAsync("document.execCommand('copy')"); });
                        menu.Items.Add("全选", null, delegate { core.ExecuteScriptAsync("document.execCommand('selectAll')"); });
                    }
                    else
                    {
                        menu.Items.Add("复制", null, delegate { core.ExecuteScriptAsync("document.execCommand('copy')"); });
                        menu.Items.Add("粘贴", null, delegate { core.ExecuteScriptAsync("document.execCommand('paste')"); });
                        menu.Items.Add("全选", null, delegate { core.ExecuteScriptAsync("document.execCommand('selectAll')"); });
                    }
                    menu.Items.Add(new ToolStripSeparator());
                    menu.Items.Add("后退", null, delegate { if (core.CanGoBack) core.GoBack(); });
                    menu.Items.Add("前进", null, delegate { if (core.CanGoForward) core.GoForward(); });
                    menu.Items.Add("刷新", null, delegate { view.Reload(); });
                    menu.Items.Add(new ToolStripSeparator());
                    menu.Items.Add("查看源代码", null, delegate { core.Navigate("view-source:" + view.Source); });
                    menu.Items.Add("检查", null, delegate { core.OpenDevToolsWindow(); });
                    e.Handled = true;
                    menu.Show(Cursor.Position);
                }
                catch { }
            };
        }

        // ---------- 下载进度 ----------
        readonly Dictionary<CoreWebView2DownloadOperation, string> _dlActive = new Dictionary<CoreWebView2DownloadOperation, string>();
        System.Windows.Forms.Timer _dlHideTimer;

        void TrackDownload(CoreWebView2DownloadOperation op, string name)
        {
            Ui(delegate
            {
                if (_dlHideTimer == null)
                {
                    _dlHideTimer = new System.Windows.Forms.Timer();
                    _dlHideTimer.Interval = 5000;
                    _dlHideTimer.Tick += delegate
                    {
                        _dlHideTimer.Stop();
                        if (_dlActive.Count == 0) { _dlLabel.Visible = false; _dlBar.Visible = false; }
                    };
                }
                _dlHideTimer.Stop();
                _dlActive[op] = name;
                op.BytesReceivedChanged += delegate { DlRefresh(); };
                op.StateChanged += delegate
                {
                    try
                    {
                        if (op.State == CoreWebView2DownloadState.Completed || op.State == CoreWebView2DownloadState.Interrupted)
                        {
                            bool done = op.State == CoreWebView2DownloadState.Completed;
                            _dlActive.Remove(op);
                            if (_dlActive.Count > 0) DlRefresh();
                            else if (done)
                            {
                                _dlBar.Value = 100;
                                _dlLabel.Text = "下载完成：" + name;
                                _dlLabel.Visible = true;
                                _dlBar.Visible = true;
                                _dlHideTimer.Interval = 5000;
                                _dlHideTimer.Start();
                            }
                            else
                            {
                                _dlLabel.Text = "下载失败：" + name;
                                _dlLabel.Visible = true;
                                _dlBar.Visible = true;
                                _dlHideTimer.Interval = 6000;
                                _dlHideTimer.Start();
                            }
                        }
                    }
                    catch { }
                };
                DlRefresh();
            });
        }

        void DlRefresh()
        {
            Ui(delegate
            {
                try
                {
                    if (_dlActive.Count == 0) return;
                    CoreWebView2DownloadOperation op = _dlActive.Keys.Last();
                    string nm = _dlActive[op];
                    string extra = _dlActive.Count > 1 ? "（共 " + _dlActive.Count + " 个）" : "";
                    double totalBytes = Convert.ToDouble(op.TotalBytesToReceive);
                    if (totalBytes > 0)
                    {
                        int pct = (int)(Convert.ToDouble(op.BytesReceived) * 100.0 / totalBytes);
                        _dlBar.Style = ProgressBarStyle.Continuous;
                        _dlBar.Value = Math.Min(100, pct);
                        _dlLabel.Text = "下载中：" + nm + extra + " " + pct + "%";
                    }
                    else
                    {
                        _dlBar.Style = ProgressBarStyle.Marquee;
                        _dlLabel.Text = "下载中：" + nm + extra;
                    }
                    _dlLabel.Visible = true;
                    _dlBar.Visible = true;
                }
                catch { }
            });
        }

        // ---------- 定时器：失效切换 / 线路巡检 / 守卫 / 空间 / 缓存 / 流量 ----------
        // 在锁定地区内找延迟最低的节点：先试上次记住的节点，再批量测速扫策略组
        // （失效切换和巡检两处原来各写了一份；30 分钟优化巡检调时 ignoreSticky=true，
        //  不认手动选的节点，只认最快速度）
        // 框死：只在 region 内找，找不到返回 null，绝不跨区。
        Tuple<string, int> BestNodeInRegion(string groupName, JArray all, string current, string region, bool ignoreSticky)
        {
            if (!ignoreSticky)
            {
                string sticky = App.GetStr(_settings, "sticky_node", "");
                if (sticky.Length > 0 && sticky != current && !Regions.IsJunkNode(sticky)
                    && Regions.RegionOf(sticky) == region)
                {
                    int? d = Regions.NodeDelay(sticky);
                    if (d != null) return Tuple.Create(sticky, d.Value);
                }
            }
            Tuple<string, int> best = null;
            if (all != null)
            {
                // 先批量测速，一次取回整组延迟（原来逐个测，一个地区 20-50 个节点最坏等几分钟）
                Dictionary<string, double> delays = null;
                bool batchOk = false;
                if (!string.IsNullOrEmpty(groupName))
                {
                    delays = Regions.GroupDelays(groupName);
                    batchOk = delays != null;
                }
                if (batchOk)
                {
                    foreach (JToken c in all)
                    {
                        string cand = (string)c;
                        if (cand == current || Regions.IsJunkNode(cand)) continue;
                        if (Regions.RegionOf(cand) != region) continue;
                        double dv;
                        if (!delays.TryGetValue(cand, out dv) || dv <= 0) continue;
                        int d = (int)dv;
                        if (best == null || d < best.Item2)
                            best = Tuple.Create(cand, d);
                    }
                    return best;   // 批量测到了就以它为准；区内没一个能测出延迟就返回 null，不再串行烧时间
                }
                // 批量接口不通才回落到逐个测（老路子，同样只认 region 内）
                foreach (JToken c in all)
                {
                    string cand = (string)c;
                    if (cand == current || Regions.IsJunkNode(cand)) continue;
                    if (Regions.RegionOf(cand) != region) continue;
                    int? d = Regions.NodeDelay(cand);
                    if (d != null && (best == null || d.Value < best.Item2))
                        best = Tuple.Create(cand, d.Value);
                }
            }
            return best;
        }

        // 切线路统一入口：PUT 成功后同步 sticky_node/locked_group 落盘，
        // 下次启动恢复和守卫纠偏都靠它定位（以前各处只 PUT 不记，重启就丢）
        void SwitchLine(string gname, string node)
        {
            ProxyCore.CoreApi("/proxies/" + Uri.EscapeDataString(gname), "PUT",
                App.NewKVObj("name", node));
            App.Set(_settings, "sticky_node", node);
            App.Set(_settings, "locked_group", gname);
            App.SaveSettings(_settings);
            _lineState.Name = node;
            _lineState.DelayT = DateTime.Now;
            _lineState.Group = gname;
        }

        JObject FetchProxies()
        {
            try
            {
                JToken data = ProxyCore.CoreApi("/proxies");
                return data == null ? null : data["proxies"] as JObject;
            }
            catch { return null; }
        }

        // now 可能是嵌套组（如「自动选择」URLTest 组）：递归解析到叶子节点判地区。
        // v31 的洞：now 是组时 RegionOf 返回 null，守卫当没事，出口跳日本也没人纠。
        static string ResolveLeaf(string now, JObject proxies, out bool isGroup)
        {
            isGroup = false;
            string cur = now;
            if (proxies == null || string.IsNullOrEmpty(cur)) return cur;
            for (int depth = 0; depth < 10; depth++)
            {
                JObject info = proxies[cur] as JObject;
                if (info == null) break;
                JArray all = info["all"] as JArray;
                string next = (string)info["now"];
                if (all == null || all.Count == 0 || string.IsNullOrEmpty(next) || next == cur) break;
                isGroup = true;
                cur = next;
            }
            return cur;
        }

        // 当前线路是否跑出锁定地区：now 是组 / 叶子地区认不出 / 地区不符，都算跑偏。
        // now 正是上次 PUT 的 sticky 叶子且地区对得上时不拉全量 /proxies（PollLine 每 5 秒跑）。
        bool LineDrifted(string now, string locked, out string leaf)
        {
            leaf = now;
            string sticky = App.GetStr(_settings, "sticky_node", "");
            if (now == sticky && Regions.RegionOf(now) == locked) return false;
            string nowRegion = Regions.RegionOf(now);
            if (nowRegion != null && nowRegion != locked) return true;
            bool isGroup;
            leaf = ResolveLeaf(now, FetchProxies(), out isGroup);
            return isGroup || Regions.RegionOf(leaf) != locked;
        }

        // 纠偏目标：优先 sticky_node（须在组内、地区匹配、不是当前值），否则区内最快
        Tuple<string, int> CorrectionTarget(string gname, JArray all, string now, string locked)
        {
            string sticky = App.GetStr(_settings, "sticky_node", "");
            if (sticky.Length > 0 && sticky != now && Regions.RegionOf(sticky) == locked && all != null)
            {
                foreach (JToken t in all)
                {
                    if ((string)t == sticky) return Tuple.Create(sticky, 0);
                }
            }
            return BestNodeInRegion(gname, all, now, locked, true);
        }

        // 启动恢复：核心起来后、加载页面前，把跑偏的线路切回锁定地区。
        // 返回 true 表示做了纠偏。没锁地区/没走核心/已在区内叶子上都不动。
        internal bool RestoreLockedLine()
        {
            string locked = App.GetStr(_settings, "locked_region", "");
            if (locked.Length == 0 || !App.CoreInUse) return false;
            Tuple<string, JObject> g = GetMainGroup();
            if (g.Item1 == null) return false;
            JToken nowTok = g.Item2["now"];
            string now = nowTok == null ? "" : (string)nowTok;
            if (now.Length == 0) return false;
            string leaf;
            if (!LineDrifted(now, locked, out leaf)) return false;
            Tuple<string, int> target = CorrectionTarget(g.Item1, g.Item2["all"] as JArray, now, locked);
            if (target == null)
            {
                ShowStatus("锁定地区「" + locked + "」暂无可用线路，保持当前「" + now + "」，不跨区", 15000);
                return false;
            }
            SwitchLine(g.Item1, target.Item1);
            SetLine(target.Item2 > 0 ? target.Item1 + " " + target.Item2 + "ms" : target.Item1);
            ShowStatus("已恢复锁定地区「" + locked + "」线路：" + target.Item1, 15000);
            return true;
        }

        // 取主策略组：优先 locked_group（用户锁定时那个组），再 PollLine 缓存组名，
        // 都不行才全量扫启发式挑（以前不认 locked_group，重启可能挑到别的组）
        Tuple<string, JObject> GetMainGroup()
        {
            string lockedGroup = App.GetStr(_settings, "locked_group", "");
            if (!string.IsNullOrEmpty(lockedGroup))
            {
                try
                {
                    JToken t = ProxyCore.CoreApi("/proxies/" + Uri.EscapeDataString(lockedGroup));
                    JObject info = t as JObject;
                    if (info != null && (string)info["type"] == "Selector")
                    {
                        _lineState.Group = lockedGroup;
                        return Tuple.Create(lockedGroup, info);
                    }
                }
                catch { }
            }
            string gname = _lineState.Group;
            if (!string.IsNullOrEmpty(gname))
            {
                try
                {
                    JToken t = ProxyCore.CoreApi("/proxies/" + Uri.EscapeDataString(gname));
                    JObject info = t as JObject;
                    if (info != null && (string)info["type"] == "Selector") return Tuple.Create(gname, info);
                }
                catch { }
            }
            Tuple<string, JObject> g = Regions.MainSelectorGroup();
            if (g.Item1 != null) _lineState.Group = g.Item1;
            return g;
        }

        void CheckNodes()
        {
            if (_fail.Busy) return;
            if (!App.GetBool(_settings, "auto_failover", true)) return;
            if (!App.CoreInUse || !ProxyCore.CoreAlive()) return;
            _fail.Busy = true;
            Task.Run(delegate ()
            {
                try
                {
                    Tuple<string, JObject> g = GetMainGroup();
                    if (g.Item1 == null) return;
                    JToken nowTok = g.Item2["now"];
                    string current = nowTok == null ? "" : (string)nowTok;
                    if (current.Length == 0) return;
                    int? delay = Regions.NodeDelay(current);
                    if (delay != null)
                    {
                        _fail.N = 0;
                        _fail.Since = DateTime.MinValue;
                        _fail.Alerted = false;
                        _fail.NoRegNoted = false;
                        SetLine(current + " " + delay + "ms");
                        return;
                    }
                    _fail.N++;
                    DateTime nowT = DateTime.Now;
                    if (_fail.Since == DateTime.MinValue)
                    {
                        _fail.Since = nowT;
                        ShowStatus("线路「" + current + "」测速失败，观察中（断网满 10 分钟才自动切换）", 15000);
                        return;
                    }
                    if ((nowT - _fail.Since).TotalSeconds < 600) return;
                    string region = App.GetStr(_settings, "locked_region", "");
                    if (region.Length == 0)
                    {
                        if (!_fail.NoRegNoted)
                        {
                            _fail.NoRegNoted = true;
                            ShowStatus("线路「" + current + "」已断网超 10 分钟，未手动锁定地区，不自动切换", 15000);
                        }
                        return;
                    }
                    Tuple<string, int> best = BestNodeInRegion(g.Item1, g.Item2["all"] as JArray, current, region, false);
                    if (best == null)
                    {
                        ShowStatus("线路「" + current + "」已失效，锁定地区内无可用线路", 15000);
                        if (!_fail.Alerted)
                        {
                            _fail.Alerted = true;
                            if (InvokeRequired)
                                BeginInvoke(new Action(delegate
                                {
                                    MessageBox.Show(this, "锁定的「" + region + "」地区线路已全部失效，自动切换无可用线路。\r\n当前保持在：" + current + "\r\n等线路恢复会自动测速确认，或手动到「代理设置 → 选择线路」换区。",
                                        "线路全部失效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                }));
                        }
                        return;
                    }
                    SwitchLine(g.Item1, best.Item1);
                    _fail.N = 0;
                    _fail.Since = DateTime.MinValue;
                    SetLine(best.Item1 + " " + best.Item2 + "ms");
                    ShowStatus("线路已断网超 10 分钟，已自动切换到「" + best.Item1 + "」", 15000);
                }
                catch { }
                finally { _fail.Busy = false; }
            });
        }

        // 每 30 分钟一次：探锁定地区内最快节点并切过去（_optTimer 驱动）
        // 框死：只在锁定地区内找；没锁地区不做；区内无可用节点保持当前，绝不跨区；
        // 只有区内最快节点比当前更快才切，当前已是最快就不动。
        // 底栏节点处双击走手动版（OptimizeLineManual）：同一引擎，但每种结果都给反馈，
        // 且不受 auto_failover 开关限制（手动指令优先），锁区铁律不变。
        bool _optBusy = false;
        void OptimizeLine() { OptimizeLineCore(false); }
        internal void OptimizeLineManual() { OptimizeLineCore(true); }
        void OptimizeLineCore(bool manual)
        {
            if (_optBusy)
            {
                if (manual) ShowStatus("正在测速切换，稍等一下", 5000);
                return;
            }
            if (!manual && !App.GetBool(_settings, "auto_failover", true)) return;
            if (!App.CoreInUse)
            {
                if (manual) ShowStatus("内置代理未启用，无法切换线路", 8000);
                return;
            }
            string region = App.GetStr(_settings, "locked_region", "");
            if (region.Length == 0)
            {
                if (manual) ShowStatus("未锁定地区，先到「代理设置 → 选择线路」锁定地区", 10000);
                return;
            }
            _optBusy = true;
            if (manual) ShowStatus("正在测速，找「" + region + "」区内最快线路…", 20000);
            Task.Run(delegate ()
            {
                try
                {
                    Tuple<string, JObject> g = GetMainGroup();
                    JToken nowTok = g.Item1 == null ? null : g.Item2["now"];
                    string current = nowTok == null ? "" : (string)nowTok;
                    if (g.Item1 == null || current.Length == 0)
                    {
                        if (manual) ShowStatus("没取到线路信息，稍后再双击试试", 8000);
                        return;
                    }
                    Tuple<string, int> best = BestNodeInRegion(g.Item1, g.Item2["all"] as JArray, current, region, true);
                    if (best == null)
                    {
                        // 区内无可用节点，保持当前不跨区
                        if (manual) ShowStatus("「" + region + "」区内暂无可用线路，保持当前「" + current + "」，不跨区", 10000);
                        return;
                    }
                    int? curDelay = Regions.NodeDelay(current);
                    string leaf;
                    bool drifted = LineDrifted(current, region, out leaf);
                    if (!drifted && curDelay != null && best.Item2 >= curDelay.Value)
                    {
                        // 当前已是区内最快，不动（跑偏时不比延迟：组/外区叶子再快也切回区内）
                        if (manual) ShowStatus("当前已是「" + region + "」区内最快线路「" + current + "」(" + curDelay.Value + "ms)", 10000);
                        return;
                    }
                    SwitchLine(g.Item1, best.Item1);
                    SetLine(best.Item1 + " " + best.Item2 + "ms");
                    ShowStatus((manual ? "" : "30 分钟巡检：") + "已切到「" + region + "」区内最快线路「" + best.Item1 + "」(" + best.Item2 + "ms)", 15000);
                    if (manual) EgressCheck(false);   // 出口显示跟着新节点刷新，免得底栏还是旧 IP/纯净度
                }
                catch
                {
                    if (manual) ShowStatus("切换失败，稍后再双击试试", 8000);
                }
                finally { _optBusy = false; }
            });
        }

        // 退出/更新重启前把各账号浏览器干净关掉：WebView2 没有显式的“Cookie 写盘”接口，
        // 干净 Dispose 视图 -> 浏览器进程正常退出 -> 登录态落盘，这是能保证的路子。
        // 原来退出时视图从不 Dispose，进程一退 Chromium 子进程被强杀，刚登录的 Cookie
        // 可能还没写到硬盘，重启就掉登录、要重收验证码。FormClosing 覆盖点 X、托盘退出、
        // 更新重启和 Revive 重启（后两条都走 Application.Exit，同样触发 FormClosing）。
        void FlushLoginState()
        {
            if (_flushedLogin) return;
            _flushedLogin = true;
            try
            {
                // 先关弹窗（与账号共用环境），再关各账号视图
                var forms = new List<Form>();
                foreach (Form fm in Application.OpenForms) forms.Add(fm);
                foreach (Form fm in forms)
                {
                    if (fm is PopupForm) { try { fm.Close(); } catch { } }
                }
                var views = new List<WebView2>(_views.Values);
                foreach (WebView2 v in views)
                {
                    try { v.Dispose(); } catch { }
                }
                if (views.Count > 0) Thread.Sleep(400);   // 给 Chromium 一点时间把登录态写完
            }
            catch { }
        }

        // 登录后读一次 Cookie，促使浏览器把登录态写盘（无显式刷盘接口，尽力而为；
        // 真正的保证是退出时的干净 Dispose，见 FlushLoginState）
        void TouchCookies(CoreWebView2 core)
        {
            try
            {
                var t = core.CookieManager.GetCookiesAsync("https://muse.ai/app");
                t.ContinueWith(delegate (Task<List<CoreWebView2Cookie>> done)
                {
                    try { var x = done.Result; } catch { }
                });
            }
            catch { }
        }

        // 出口自检：经核心端口查真实出口 IP/地区/ISP，证明没跳区（借 MuseDeck 的审计思路，简化版）。
        // 只走核心端口查，查不到就报“未取到”，绝不直连兜底——直连测的是家里宽带 IP，会误导。
        internal class EgressInfo
        {
            public string Ip, Country, Code, Isp, RegionCn, Text, Tip, City, Asn;
            public int Purity = -1;      // 纯净度 0-100，-1 = 没取到
            public bool? Residential;    // true 住宅 / false 机房 / null 未知
            public bool? Broadcast;      // true 广播 / false 原生 / null 未知
            public bool Match;
        }

        // 地区判定 + 底栏文字 + 悬停详情，两条通道共用；字段缺失就不显示对应项
        static void FinishEgress(EgressInfo info, string lockedRegion)
        {
            info.RegionCn = Regions.RegionOf(info.Code);
            if (info.RegionCn == null) info.RegionCn = Regions.RegionOf(info.Country);
            string where = info.RegionCn != null ? info.RegionCn : (info.Country ?? "");
            // IPv6 地址太长，底栏截断显示（悬停看全），免得挤掉状态反馈
            string ipShow = info.Ip != null && info.Ip.IndexOf(':') >= 0 && info.Ip.Length > 22
                ? info.Ip.Substring(0, 19) + "…" : info.Ip;
            info.Text = "出口 " + ipShow + (where.Length > 0 ? " · " + where : "")
                + (info.Purity >= 0 ? " · 纯净度" + info.Purity : " · 纯净度未取到");
            string tip = "出口 IP：" + info.Ip
                + "\r\n国家：" + (info.Country ?? "") + (string.IsNullOrEmpty(info.Code) ? "" : " (" + info.Code + ")");
            if (!string.IsNullOrEmpty(info.City)) tip += "\r\n城市：" + info.City;
            if (!string.IsNullOrEmpty(info.Isp))
                tip += "\r\nISP：" + info.Isp + (string.IsNullOrEmpty(info.Asn) ? "" : " (AS" + info.Asn + ")");
            if (info.Residential.HasValue) tip += "\r\n类型：" + (info.Residential.Value ? "住宅 IP" : "机房 IP");
            if (info.Broadcast.HasValue) tip += "\r\n" + (info.Broadcast.Value ? "广播 IP" : "原生 IP");
            if (info.Purity >= 0) tip += "\r\n纯净度：" + info.Purity + "（越高越干净）";
            else tip += "\r\n纯净度未取到（详情见 代理核心/出口自检.log）";
            tip += "\r\n点击重新检测";
            info.Tip = tip;
            info.Match = string.IsNullOrEmpty(lockedRegion) || info.RegionCn == lockedRegion;
        }

        // 主通道 ippure：带纯净度（100 - fraudScore）和住宅/广播标记。
        // 接口官方注明测试阶段可能变动，IPv6 响应无 fraudScore 等字段，解析必须容错。
        internal static EgressInfo ParseIppure(string json, string lockedRegion)
        {
            try
            {
                JObject o = JObject.Parse(json);
                var info = new EgressInfo();
                info.Ip = (string)o["ip"];
                if (string.IsNullOrEmpty(info.Ip)) return null;
                info.Country = (string)o["country"];
                info.Code = (string)o["countryCode"];
                info.City = (string)o["city"];
                info.Isp = (string)o["asOrganization"];
                JToken asn = o["asn"];
                if (asn != null && asn.Type != JTokenType.Null) info.Asn = asn.ToString();
                JToken fs = o["fraudScore"];
                double fsVal;
                bool fsOk = false;
                if (fs != null && (fs.Type == JTokenType.Integer || fs.Type == JTokenType.Float))
                {
                    fsVal = (double)fs;
                    fsOk = true;
                }
                else if (fs != null && fs.Type == JTokenType.String
                    && double.TryParse((string)fs, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out fsVal))
                {
                    fsOk = true;   // 接口偶尔把分数发成字符串，兼容掉
                }
                else fsVal = 0;
                if (fsOk)
                {
                    int score = (int)Math.Round(fsVal);
                    if (score < 0) score = 0;
                    if (score > 100) score = 100;
                    info.Purity = 100 - score;
                }
                JToken res = o["isResidential"];
                if (res != null && res.Type == JTokenType.Boolean) info.Residential = (bool)res;
                JToken bc = o["isBroadcast"];
                if (bc != null && bc.Type == JTokenType.Boolean) info.Broadcast = (bool)bc;
                FinishEgress(info, lockedRegion);
                return info;
            }
            catch { return null; }
        }

        // 兜底通道 ipwho.is：只有 IP + 地区 + ISP，无纯净度
        internal static EgressInfo ParseEgress(string json, string lockedRegion)
        {
            try
            {
                JObject o = JObject.Parse(json);
                JToken succ = o["success"];
                if (succ == null || succ.Type != JTokenType.Boolean || !(bool)succ) return null;
                var info = new EgressInfo();
                info.Ip = (string)o["ip"];
                info.Country = (string)o["country"];
                info.Code = (string)o["country_code"];
                JObject conn = o["connection"] as JObject;
                if (conn != null)
                {
                    info.Isp = (string)conn["isp"];
                    if (string.IsNullOrEmpty(info.Isp)) info.Isp = (string)conn["org"];
                }
                if (string.IsNullOrEmpty(info.Ip)) return null;
                FinishEgress(info, lockedRegion);
                return info;
            }
            catch { return null; }
        }

        EgressInfo TryEgress(string url, string locked, bool ippure)
        {
            try
            {
                string json = ProxyCore.FetchViaProxies(url, "Muse-EgressCheck", 10,
                    new string[] { "http://127.0.0.1:" + App.CorePort },
                    delegate (HttpClient c) { return c.GetStringAsync(url).GetAwaiter().GetResult(); });
                return ippure ? ParseIppure(json, locked) : ParseEgress(json, locked);
            }
            catch { return null; }
        }

        // ippure 对 IPv6 出口不返回纯净度：拿到 IPv6 且无纯净度时，改走 IPv4 再查一次
        internal static bool NeedsIpv4Retry(EgressInfo info)
        {
            return info != null && info.Purity < 0 && info.Ip != null && info.Ip.IndexOf(':') >= 0;
        }

        // 从 DoH 响应里取第一个 A 记录
        internal static string ParseDohA(string json)
        {
            try
            {
                JObject o = JObject.Parse(json);
                JArray ans = o["Answer"] as JArray;
                if (ans == null) return null;
                foreach (JToken t in ans)
                {
                    JObject a = t as JObject;
                    if (a == null) continue;
                    JToken ty = a["type"];
                    string data = (string)a["data"];
                    if (ty != null && ty.Type == JTokenType.Integer && (int)ty == 1
                        && !string.IsNullOrEmpty(data) && data.IndexOf(':') < 0)
                        return data;
                }
                return null;
            }
            catch { return null; }
        }

        // 出口自检失败留日志（代理核心/出口自检.log）：IPv4 重试哪一阶段挂的一眼能看
        static void EgressLog(string stage, string detail)
        {
            try
            {
                Directory.CreateDirectory(App.CoreDir());
                string p = Path.Combine(App.CoreDir(), "出口自检.log");
                File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + " [" + stage + "] " + detail + "\r\n", new UTF8Encoding(false));
            }
            catch { }
        }

        EgressInfo TryIppureIpv4(string locked)
        {
            string doh;
            try
            {
                string dohUrl = "https://dns.google/resolve?name=my.ippure.com&type=A";
                doh = ProxyCore.FetchViaProxies(dohUrl, "Muse-EgressCheck", 10,
                    new string[] { "http://127.0.0.1:" + App.CorePort },
                    delegate (HttpClient c) { return c.GetStringAsync(dohUrl).GetAwaiter().GetResult(); });
            }
            catch (Exception ex)
            {
                EgressLog("doh", "DoH 查询失败：" + ex.GetType().Name + " " + ex.Message);
                return null;
            }
            string ip = ParseDohA(doh);
            if (ip == null)
            {
                EgressLog("doh", "DoH 响应无 A 记录");
                return null;
            }
            string body = FetchIppureViaIpv4("127.0.0.1", App.CorePort, ip);
            if (body == null)
            {
                EgressLog(Ipv4FailStage ?? "http", "IPv4 重试失败（目标 " + ip + "）");
                return null;
            }
            EgressInfo info = ParseIppure(body, locked);
            if (info == null) EgressLog("parse", "IPv4 响应解析失败");
            return info;
        }

        // IPv6 出口无纯净度时改走 IPv4 再查；结果须是 IPv4、带纯净度、地区与锁定一致才替换
        EgressInfo RetryIpv4(EgressInfo info, string locked)
        {
            EgressInfo info4 = TryIppureIpv4(locked);
            if (info4 == null) return info;
            if (info4.Purity < 0)
            {
                EgressLog("reject", "IPv4 响应仍无纯净度，保留原出口显示");
                return info;
            }
            if (info4.Ip == null || info4.Ip.IndexOf(':') >= 0)
            {
                EgressLog("reject", "重试结果不是 IPv4 出口，保留原出口显示");
                return info;
            }
            if (!string.IsNullOrEmpty(locked) && info4.RegionCn != locked)
            {
                EgressLog("reject", "IPv4 出口地区「" + (info4.RegionCn ?? info4.Country)
                    + "」与锁定「" + locked + "」不符，保留原出口显示");
                return info;
            }
            return info4;
        }

        // IPv4 重试失败阶段（doh/connect/tls/http），TryIppureIpv4 据此写日志
        internal static string Ipv4FailStage;

        // 经核心代理 CONNECT 到 ippure 的 IPv4 地址、TLS SNI 仍用域名，迫使出口走 IPv4
        // （节点出口是 IPv6 时 ippure 不返回纯净度，IPv4 才返回；2026-12-16 实测确认）
        internal static string FetchIppureViaIpv4(string proxyHost, int proxyPort, string targetIp)
        {
            Ipv4FailStage = null;
            TcpClient tcp = null;
            try
            {
                tcp = new TcpClient();
                IAsyncResult ar = tcp.BeginConnect(proxyHost, proxyPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(8000)) { Ipv4FailStage = "connect"; return null; }
                tcp.EndConnect(ar);
                NetworkStream ns = tcp.GetStream();
                ns.ReadTimeout = 8000;
                ns.WriteTimeout = 8000;
                byte[] cb = Encoding.ASCII.GetBytes(
                    "CONNECT " + targetIp + ":443 HTTP/1.1\r\nHost: " + targetIp + ":443\r\n\r\n");
                ns.Write(cb, 0, cb.Length);
                string head = ReadHeaderBlock(ns);
                if (head == null || head.IndexOf(" 200") < 0) { Ipv4FailStage = "connect"; return null; }
                using (SslStream ssl = new SslStream(ns, false))
                {
                    ssl.ReadTimeout = 8000;
                    ssl.WriteTimeout = 8000;
                    try { ssl.AuthenticateAsClient("my.ippure.com"); }
                    catch { Ipv4FailStage = "tls"; return null; }
                    byte[] rb = Encoding.ASCII.GetBytes(
                        "GET /v1/info HTTP/1.1\r\nHost: my.ippure.com\r\nUser-Agent: Muse-EgressCheck\r\n"
                        + "Accept: application/json\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n");
                    ssl.Write(rb, 0, rb.Length);
                    ssl.Flush();
                    MemoryStream ms = new MemoryStream();
                    byte[] buf = new byte[8192];
                    int n;
                    while ((n = ssl.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    string body = ExtractHttpBody(Encoding.UTF8.GetString(ms.ToArray()));
                    if (body == null) Ipv4FailStage = "http";
                    return body;
                }
            }
            catch
            {
                if (Ipv4FailStage == null) Ipv4FailStage = "http";
                return null;
            }
            finally { if (tcp != null) try { tcp.Close(); } catch { } }
        }

        // 逐字节读到响应头结束，避免多读进 TLS 字节
        static string ReadHeaderBlock(NetworkStream ns)
        {
            MemoryStream ms = new MemoryStream();
            int b;
            while (ms.Length < 16384 && (b = ns.ReadByte()) >= 0)
            {
                ms.WriteByte((byte)b);
                if (ms.Length >= 4)
                {
                    byte[] a = ms.ToArray();
                    int l = a.Length;
                    if (a[l - 4] == 13 && a[l - 3] == 10 && a[l - 2] == 13 && a[l - 1] == 10)
                        return Encoding.ASCII.GetString(a);
                }
            }
            return null;
        }

        internal static string ExtractHttpBody(string resp)
        {
            if (string.IsNullOrEmpty(resp)) return null;
            int idx = resp.IndexOf("\r\n\r\n");
            if (idx < 0) return null;
            string head = resp.Substring(0, idx);
            if (head.IndexOf(" 200") < 0) return null;
            string body = resp.Substring(idx + 4);
            if (head.ToLowerInvariant().IndexOf("transfer-encoding: chunked") >= 0)
                body = Dechunk(body);
            return body;
        }

        internal static string Dechunk(string s)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                int pos = 0;
                while (pos < s.Length)
                {
                    int eol = s.IndexOf("\r\n", pos);
                    if (eol < 0) break;
                    string sizeText = s.Substring(pos, eol - pos).Trim();
                    int semi = sizeText.IndexOf(';');
                    if (semi >= 0) sizeText = sizeText.Substring(0, semi);
                    int size = Convert.ToInt32(sizeText, 16);
                    if (size <= 0) break;
                    int start = eol + 2;
                    if (start + size > s.Length) size = s.Length - start;
                    sb.Append(s.Substring(start, size));
                    pos = start + size + 2;
                }
                return sb.ToString();
            }
            catch { return s; }
        }

        void EgressCheck(bool manual)
        {
            if (_egressBusy) return;
            _egressBusy = true;
            Task.Run(delegate ()
            {
                string locked = App.GetStr(_settings, "locked_region", "");
                // 双通道：先 ippure（带纯净度），失败再 ipwho.is 兜底；都只走核心端口。
                // 任一通道拿到 IPv6 且无纯净度，都改走 IPv4 再查一次补纯净度。
                EgressInfo info = TryEgress("https://my.ippure.com/v1/info", locked, true);
                if (NeedsIpv4Retry(info)) info = RetryIpv4(info, locked);
                if (info == null)
                {
                    info = TryEgress("https://ipwho.is/", locked, false);
                    if (NeedsIpv4Retry(info)) info = RetryIpv4(info, locked);
                }
                _egressBusy = false;
                if (info != null)
                {
                    Ui(delegate
                    {
                        _egressLabel.Text = info.Text;
                        _egressLabel.ToolTipText = info.Tip;
                        _egressLabel.ForeColor = info.Match ? SystemColors.ControlText : Color.Red;
                    });
                    if (!info.Match)
                        ShowStatus("出口自检：当前出口在「" + (info.RegionCn ?? info.Country) + "」，不是锁定的「"
                            + locked + "」，可能跳区了", 20000);
                }
                else
                {
                    Ui(delegate { _egressLabel.Text = "出口 未取到"; });
                    if (manual)
                        ShowStatus("出口自检没取到：核心没起来或出口不通，稍后再点一次", 10000);
                    else if (_egressAutoTries < 2)
                    {
                        _egressAutoTries++;
                        App.OneShot(15000, delegate { EgressCheck(false); });
                    }
                }
            });
        }

        // ===== 额度显示（v33）=====
        // 取数走 muse.ai 的 Next.js Server Action fetchSubscriptionAction：
        // POST / 带 next-action 头 + 该账号 Cookie 鉴权，响应 RSC 文本流里找 subscription 节点。
        // action_id 硬编码默认值，失效时抓首页 JS 搜 createServerReference 自愈并落盘。
        // 请求经核心端口 17890 发（和页面同一出口，锁区不变）；只借接口思路，自行实现。
        internal static string QuotaBaseUrl = "https://muse.ai";
        const string DefaultQuotaActionId = "40e0249eeae158685b6a8d0c3b203f53dd4f2c7d63";

        internal class QuotaInfo
        {
            public string Account;
            public int? Remaining;      // 剩余百分比 0-100，null = 没取到/无限
            public bool Unlimited;
            public string Plan;         // 套餐名（Plus/订阅版/免费版…）
            public string State;        // usage.state
            public string QuotaStatus;  // NORMAL/LOW/DEPLETED
            public DateTime? ResetsAt;  // 本地时间
            public double? TopupBalance;
            public double? TopupTotal;
            public DateTime FetchedAt;
            public string Error;        // null = 取数成功
        }

        internal static string QuotaButtonText(string account, QuotaInfo info)
        {
            if (info == null) return account + " 额度…";
            if (info.Unlimited) return account + " 无限";
            if (info.Remaining.HasValue) return account + " 剩" + info.Remaining.Value + "%";
            return account + " 额度未取到";
        }

        internal static string QuotaTipText(string account, QuotaInfo info)
        {
            if (info == null) return "账号「" + account + "」额度正在取…";
            var sb = new StringBuilder();
            sb.Append("账号「").Append(account).Append("」");
            if (!string.IsNullOrEmpty(info.Plan)) sb.Append(" · ").Append(info.Plan);
            if (info.Unlimited) sb.Append("\r\n无限额度");
            else if (info.Remaining.HasValue)
                sb.Append("\r\n剩余 ").Append(info.Remaining.Value).Append("%（已用 ")
                  .Append(100 - info.Remaining.Value).Append("%）");
            else sb.Append("\r\n额度未取到").Append(string.IsNullOrEmpty(info.Error) ? "" : "：" + info.Error);
            if (info.ResetsAt.HasValue)
                sb.Append("\r\n重置：").Append(info.ResetsAt.Value.ToString("MM-dd HH:mm"))
                  .Append("（").Append(ResetCountdown(info.ResetsAt.Value)).Append("）");
            if (info.TopupBalance.HasValue)
            {
                sb.Append("\r\n加量包余额：").Append(info.TopupBalance.Value.ToString("0.##"));
                if (info.TopupTotal.HasValue) sb.Append(" / ").Append(info.TopupTotal.Value.ToString("0.##"));
            }
            sb.Append("\r\n更新于 ").Append(info.FetchedAt.ToString("HH:mm:ss"));
            return sb.ToString();
        }

        static string ResetCountdown(DateTime resetsAt)
        {
            TimeSpan d = resetsAt - DateTime.Now;
            if (d.TotalMinutes <= 1) return "即将重置";
            if (d.TotalMinutes < 60) return "约 " + (int)Math.Ceiling(d.TotalMinutes) + " 分钟后";
            if (d.TotalHours < 24) return "约 " + (int)Math.Round(d.TotalHours) + " 小时后";
            return "约 " + (int)Math.Round(d.TotalDays) + " 天后";
        }

        void UpdateQuotaCard(string account)
        {
            AccCard card;
            if (!_accCards.TryGetValue(account, out card)) return;
            QuotaInfo info;
            _quotas.TryGetValue(account, out info);
            bool cur = account == _currentAccount;
            if (info == null)
            {
                card.Pct.Text = "额度…";
                card.Pct.ForeColor = Color.FromArgb(110, 110, 110);
                card.BarFill.Width = 0;
                card.Sub.Text = "正在取额度…";
            }
            else if (info.Unlimited)
            {
                card.Pct.Text = "无限";
                card.Pct.ForeColor = Color.FromArgb(0, 120, 215);
                card.BarFill.Width = card.BarBg.Width;
                card.BarFill.BackColor = Color.FromArgb(0, 120, 215);
                card.Sub.Text = (info.Plan ?? "") + " · 无限额度";
            }
            else if (info.Remaining.HasValue)
            {
                int rem = info.Remaining.Value;
                card.Pct.Text = "剩 " + rem + "%";
                card.Pct.ForeColor = rem <= 10 ? Color.FromArgb(192, 57, 43)
                    : cur ? Color.FromArgb(0, 120, 215) : Color.FromArgb(32, 32, 32);
                card.BarFill.Width = Math.Max(rem > 0 ? 4 : 0,
                    card.BarBg.Width * rem / 100);
                card.BarFill.BackColor = rem <= 10
                    ? Color.FromArgb(192, 57, 43) : Color.FromArgb(0, 120, 215);
                string sub = info.Plan ?? "";
                if (info.ResetsAt.HasValue)
                    sub += (sub.Length > 0 ? " · " : "")
                        + ((info.ResetsAt.Value - DateTime.Now).TotalHours >= 24
                            ? info.ResetsAt.Value.ToString("MM-dd HH:mm") + " 重置"
                            : ResetCountdown(info.ResetsAt.Value) + "重置");
                card.Sub.Text = sub;
            }
            else
            {
                card.Pct.Text = "额度未取到";
                card.Pct.ForeColor = Color.FromArgb(110, 110, 110);
                card.BarFill.Width = 0;
                card.Sub.Text = info.Error ?? "";
            }
            card.Pct.Left = card.Root.Width - 12 - card.Pct.Width;
            if (_quotaTip != null)
            {
                string tip = QuotaTipText(DisplayName(account), info);
                _quotaTip.SetToolTip(card.Root, tip);
                _quotaTip.SetToolTip(card.Name, tip);
                _quotaTip.SetToolTip(card.Pct, tip);
                _quotaTip.SetToolTip(card.Sub, tip);
            }
        }

        void RefreshAllQuotas()
        {
            int i = 0;
            foreach (string name in _accounts)
            {
                string n = name;
                int delay = i * 1000;   // 错开 1 秒一个，免得几个号同一瞬间打过去
                if (delay == 0) RefreshQuota(n, true);
                else App.OneShot(delay, delegate { RefreshQuota(n, true); });
                i++;
            }
        }

        void RefreshQuota(string account, bool force)
        {
            if (account == null || _quotaBusy.Contains(account)) return;
            DateTime last;
            if (!force && _quotaAttempt.TryGetValue(account, out last)
                && (DateTime.Now - last).TotalSeconds < 60) return;
            QuotaInfo cur;
            if (!force && _quotas.TryGetValue(account, out cur) && cur.Error == null
                && (DateTime.Now - cur.FetchedAt).TotalMinutes < 5) return;
            if (!App.CoreInUse)
            {
                SetQuotaError(account, "内置代理未启用");
                return;
            }
            WebView2 view;
            _views.TryGetValue(account, out view);
            CoreWebView2 core = null;
            try { core = view == null ? null : view.CoreWebView2; } catch { }
            if (core == null)
            {
                // 视图还没预热好，等一会重试（最多 6 次），别把「未打开」误报成额度没了
                int tries;
                _quotaRetries.TryGetValue(account, out tries);
                if (tries < 6)
                {
                    _quotaRetries[account] = tries + 1;
                    App.OneShot(10000, delegate { RefreshQuota(account, true); });
                }
                else SetQuotaError(account, "账号页面还没打开");
                return;
            }
            _quotaRetries[account] = 0;
            _quotaBusy.Add(account);
            _quotaAttempt[account] = DateTime.Now;
            string viewSource = null;
            try { viewSource = view.Source == null ? null : view.Source.ToString(); } catch { }
            ReadQuotaCookies(account, core, viewSource, delegate (string cookie)
            {
                if (cookie.Length == 0)
                {
                    Ui(delegate
                    {
                        _quotaBusy.Remove(account);
                        SetQuotaError(account, "没读到登录 Cookie（详情见额度.log）");
                    });
                    return;
                }
                // 页面内取数优先（v41）：外部请求 action_id 自愈抓不到（首页 JS 里没有
                // fetchSubscriptionAction 分包），改在页面上下文找已加载分包里的
                // 当前 action_id + 同源 fetch。失败再走外部请求兜底。
                FetchQuotaInPage(account, core, delegate (QuotaInfo pageInfo)
                {
                    if (pageInfo != null && pageInfo.Error == null)
                    {
                        Ui(delegate
                        {
                            _quotaBusy.Remove(account);
                            _quotas[account] = pageInfo;
                            UpdateQuotaCard(account);
                            MaybeQuotaHint();
                        });
                        return;
                    }
                    Task.Run(delegate ()
                    {
                        QuotaInfo info = FetchQuota(account, cookie);
                        Ui(delegate
                        {
                            _quotaBusy.Remove(account);
                            _quotas[account] = info;
                            UpdateQuotaCard(account);
                            MaybeQuotaHint();
                        });
                    });
                });
            });
        }

        // 页面内额度取数：注入 JS 找 action_id 并同源 POST，结果存 window.__museQuota，
        // C# 轮询读取。done 回调在 UI 线程，失败传带 Error 的 QuotaInfo（调用方走兜底）。
        void FetchQuotaInPage(string account, CoreWebView2 core, Action<QuotaInfo> done)
        {
            string script =
                "(function(){try{window.__museQuota=null;var urls=[];"
                + "try{performance.getEntriesByType('resource').forEach(function(e){"
                + "if(e.name.indexOf('/_next/static/')>=0&&e.name.slice(-3)==='.js'"
                + "&&urls.indexOf(e.name)<0)urls.push(e.name);});}catch(e){}"
                + "document.querySelectorAll('script[src]').forEach(function(s){"
                + "if(s.src.indexOf('/_next/static/')>=0&&urls.indexOf(s.src)<0)urls.push(s.src);});"
                + "function extract(js){var pos=js.indexOf('fetchSubscriptionAction');"
                + "if(pos<0)return null;var start=Math.max(0,pos-220);"
                + "var slice=js.substring(start,pos);"
                + "var ri=slice.lastIndexOf('createServerReference');"
                + "if(ri>0)slice=slice.substring(ri);"
                + "var parts=slice.split('\"');"
                + "for(var i=parts.length-1;i>=0;i--){var p=parts[i];"
                + "if(p.length>=32&&p.length<=64&&/^[0-9a-fA-F]+$/.test(p))return p;}"
                + "return null;}"
                + "function post(id){fetch('/',{method:'POST',credentials:'include',"
                + "headers:{'Accept':'text/x-component',"
                + "'Content-Type':'text/plain;charset=UTF-8','next-action':id},"
                + "body:'[{\\\"includeAgreement\\\":true}]'})"
                + ".then(function(r){return r.text().then(function(t){"
                + "window.__museQuota={status:r.status,id:id.substring(0,8),"
                + "urls:urls.length,text:t.substring(0,200000)};});})"
                + ".catch(function(e){window.__museQuota={error:String(e),urls:urls.length};});}"
                + "var i=0;function next(){if(i>=urls.length){"
                + "window.__museQuota={error:'no-action-id',urls:urls.length};return;}"
                + "var u=urls[i++];fetch(u,{credentials:'include'})"
                + ".then(function(r){return r.text();})"
                + ".then(function(js){var id=extract(js);if(id)post(id);else next();})"
                + ".catch(function(){next();});}"
                + "next();return 'started:'+urls.length;"
                + "}catch(e){window.__museQuota={error:String(e)};return 'err';}})()";
            Ui(delegate
            {
                try
                {
                    core.ExecuteScriptAsync(script).ContinueWith(
                        delegate (Task<string> t)
                        {
                            Ui(delegate
                            {
                                string r = null;
                                try { r = t.Result; } catch { }
                                QuotaLog(account, "页面内取数注入结果 " + (r ?? "null"));
                                PollPageQuota(account, core, 0, done);
                            });
                        });
                }
                catch (Exception ex)
                {
                    QuotaLog(account, "页面内取数注入异常 " + ex.GetType().Name);
                    done(new QuotaInfo { Account = account, Error = "页面内取数注入失败" });
                }
            });
        }

        void PollPageQuota(string account, CoreWebView2 core, int tries,
            Action<QuotaInfo> done)
        {
            if (tries > 35)
            {
                QuotaLog(account, "页面内取数超时（25秒）");
                done(new QuotaInfo { Account = account, Error = "页面内取数超时" });
                return;
            }
            Ui(delegate
            {
                try
                {
                    core.ExecuteScriptAsync(
                        "window.__museQuota?JSON.stringify(window.__museQuota):''")
                        .ContinueWith(delegate (Task<string> t)
                        {
                            Ui(delegate
                            {
                                string raw = null;
                                try { raw = t.Result; } catch { }
                                string json = null;
                                try
                                {
                                    JToken tok = JToken.Parse(raw ?? "null");
                                    json = tok.Type == JTokenType.String ? (string)tok : null;
                                }
                                catch { }
                                if (string.IsNullOrEmpty(json))
                                {
                                    App.OneShot(700, delegate
                                    {
                                        PollPageQuota(account, core, tries + 1, done);
                                    });
                                    return;
                                }
                                QuotaInfo info = ParsePageQuotaResult(account, json);
                                done(info);
                            });
                        });
                }
                catch (Exception ex)
                {
                    QuotaLog(account, "页面内取数轮询异常 " + ex.GetType().Name);
                    done(new QuotaInfo { Account = account, Error = "页面内取数轮询失败" });
                }
            });
        }

        internal QuotaInfo ParsePageQuotaResult(string account, string json)
        {
            try
            {
                JObject o = JObject.Parse(json);
                string error = o["error"] == null ? null : (string)o["error"];
                int urls = o["urls"] == null ? -1 : (int)o["urls"];
                if (!string.IsNullOrEmpty(error))
                {
                    QuotaLog(account, "页面内取数失败 " + error + "（候选JS " + urls + " 个）");
                    return new QuotaInfo { Account = account, Error = "页面内取数失败" };
                }
                int status = o["status"] == null ? 0 : (int)o["status"];
                string idPrefix = o["id"] == null ? "" : (string)o["id"];
                string text = o["text"] == null ? "" : (string)o["text"];
                QuotaLog(account, "页面内取数 HTTP " + status + " action_id=" + idPrefix
                    + "… 候选JS " + urls + " 个 响应长度 " + text.Length);
                if (status < 200 || status >= 300)
                    return new QuotaInfo { Account = account, Error = "页面内接口 HTTP " + status };
                QuotaInfo info = ParseQuotaResponse(text, account);
                if (info == null)
                {
                    string snippet = text.Replace("\r", " ").Replace("\n", " ");
                    if (snippet.Length > 200) snippet = snippet.Substring(0, 200);
                    QuotaLog(account, "页面内响应解析不到额度：" + snippet);
                    return new QuotaInfo { Account = account, Error = "页面内响应解析不到额度" };
                }
                return info;
            }
            catch (Exception ex)
            {
                QuotaLog(account, "页面内结果解析异常 " + ex.GetType().Name);
                return new QuotaInfo { Account = account, Error = "页面内结果解析失败" };
            }
        }

        // Cookie 读取（v35 修）：会话 Cookie 可能挂在 /app 路径或 www 子域下，
        // 只查 https://muse.ai（路径 /）会一个都读不到（v34 真机五号全灭就是这个）。
        // 改成多 URI 逐个查、合并去重；读不到时日志写明每个 URI 返回几个、读到哪些名字。
        internal class CookieEntry
        {
            public string Name;
            public string Value;
        }

        internal static List<string> QuotaCookieUris(string viewSource)
        {
            var uris = new List<string>();
            if (!string.IsNullOrEmpty(viewSource) && viewSource.Contains("muse.ai"))
                uris.Add(viewSource);
            foreach (string u in new string[]
            {
                "https://muse.ai/app",
                "https://muse.ai/",
                "https://www.muse.ai/app",
                "https://www.muse.ai/"
            })
            {
                if (!uris.Contains(u)) uris.Add(u);
            }
            return uris;
        }

        // 合并多 URI 读到的 Cookie（v37 修）：只按名字去重，不做域名过滤——
        // GetCookiesAsync(uri) 本身已按 muse.ai 地址限定范围；v35/v36 读 c.Domain/c.Path
        // 在真机抛 NotImplementedException，14 个 Cookie 全被异常吞掉。
        internal static string BuildCookieHeader(List<CookieEntry> entries)
        {
            var seen = new HashSet<string>();
            var parts = new List<string>();
            foreach (CookieEntry e in entries)
            {
                if (e == null || string.IsNullOrEmpty(e.Name)) continue;
                if (!seen.Add(e.Name)) continue;
                parts.Add(e.Name + "=" + (e.Value ?? ""));
            }
            return string.Join("; ", parts.ToArray());
        }

        void ReadQuotaCookies(string account, CoreWebView2 core, string viewSource,
            Action<string> done)
        {
            List<string> uris = QuotaCookieUris(viewSource);
            var entries = new List<CookieEntry>();
            var diag = new List<string>();
            ReadQuotaCookiesStep(account, core, uris, 0, entries, diag, done);
        }

        void ReadQuotaCookiesStep(string account, CoreWebView2 core, List<string> uris,
            int idx, List<CookieEntry> entries, List<string> diag, Action<string> done)
        {
            if (idx >= uris.Count)
            {
                string header = BuildCookieHeader(entries);
                var names = new List<string>();
                var seenNames = new HashSet<string>();
                foreach (CookieEntry e in entries)
                    if (seenNames.Add(e.Name)) names.Add(e.Name);
                QuotaLog(account, "Cookie 读取："
                    + string.Join("；", diag.ToArray())
                    + "；合并前 " + entries.Count + " 个，去重后 " + names.Count + " 个"
                    + (names.Count > 0
                        ? "（" + string.Join(", ", names.ToArray()) + "）" : ""));
                done(header);
                return;
            }
            string uri = uris[idx];
            // GetCookiesAsync 必须在 UI 线程调（v35/v36 在 ContinueWith 线程池里调后续 URI，
            // 真机抛 InvalidOperationException）；每步都切回 UI 线程再发下一查。
            Ui(delegate
            {
                try
                {
                    core.CookieManager.GetCookiesAsync(uri)
                        .ContinueWith(delegate (Task<List<CoreWebView2Cookie>> t)
                        {
                            // Cookie 对象是 COM 对象，只能在 UI 线程碰（v37 在线程池读
                            // Name/Value，每个都抛异常被静默吞掉：读到 14 个合并前 0 个）。
                            // 整段处理切回 UI 线程。
                            Ui(delegate
                            {
                                try
                                {
                                    List<CoreWebView2Cookie> list = t.Result;
                                    diag.Add(uri + "→" + list.Count + "个");
                                    int bad = 0;
                                    string badType = "";
                                    foreach (CoreWebView2Cookie c in list)
                                    {
                                        try
                                        {
                                            entries.Add(new CookieEntry
                                            {
                                                Name = c.Name,
                                                Value = c.Value
                                            });
                                        }
                                        catch (Exception ex)
                                        {
                                            bad++;
                                            badType = ex.GetType().Name;
                                        }
                                    }
                                    if (bad > 0)
                                        diag.Add(uri + "读名值失败" + bad + "个(" + badType + ")");
                                }
                                catch (Exception ex)
                                {
                                    diag.Add(uri + "→异常" + ex.GetType().Name);
                                }
                                ReadQuotaCookiesStep(account, core, uris, idx + 1,
                                    entries, diag, done);
                            });
                        });
                }
                catch (Exception ex)
                {
                    diag.Add(uri + "→异常" + ex.GetType().Name);
                    ReadQuotaCookiesStep(account, core, uris, idx + 1, entries, diag, done);
                }
            });
        }

        void SetQuotaError(string account, string error)
        {
            _quotas[account] = new QuotaInfo
            {
                Account = account,
                Error = error,
                FetchedAt = DateTime.Now
            };
            UpdateQuotaCard(account);
            QuotaLog(account, error);
        }

        static void QuotaLog(string account, string detail)
        {
            try
            {
                Directory.CreateDirectory(App.CoreDir());
                File.AppendAllText(Path.Combine(App.CoreDir(), "额度.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + account + "] " + detail + "\r\n",
                    new UTF8Encoding(false));
            }
            catch { }
        }

        // 当前号额度耗尽/过低时提示可切到余量最多的号（只提示，不自动切）
        void MaybeQuotaHint()
        {
            if (_currentAccount == null) return;
            QuotaInfo cur;
            if (!_quotas.TryGetValue(_currentAccount, out cur) || cur.Unlimited
                || !cur.Remaining.HasValue || cur.Remaining.Value > 10) return;
            string bestName = null;
            int bestRem = -1;
            foreach (KeyValuePair<string, QuotaInfo> kv in _quotas)
            {
                if (kv.Key == _currentAccount) continue;
                int rem = kv.Value.Unlimited ? 101
                    : kv.Value.Remaining.HasValue ? kv.Value.Remaining.Value : -1;
                if (rem > bestRem) { bestRem = rem; bestName = kv.Key; }
            }
            if (bestName == null || bestRem <= cur.Remaining.Value + 10) return;
            DateTime lastHint;
            if (_quotaHintAt.TryGetValue(_currentAccount, out lastHint)
                && (DateTime.Now - lastHint).TotalHours < 1) return;
            _quotaHintAt[_currentAccount] = DateTime.Now;
            ShowStatus("账号「" + DisplayName(_currentAccount) + "」额度只剩 " + cur.Remaining.Value
                + "%，账号「" + DisplayName(bestName) + "」还剩 " + (bestRem > 100 ? "无限" : bestRem + "%")
                + "，可切过去用", 20000);
        }

        string CurrentQuotaActionId()
        {
            if (!string.IsNullOrEmpty(_quotaActionId)) return _quotaActionId;
            string saved = App.GetStr(_settings, "quota_action_id", "");
            _quotaActionId = saved.Length > 0 ? saved : DefaultQuotaActionId;
            return _quotaActionId;
        }

        QuotaInfo FetchQuota(string account, string cookie)
        {
            try
            {
                string id = CurrentQuotaActionId();
                QuotaLog(account, "额度请求 action_id=" + id.Substring(0, Math.Min(8, id.Length)) + "…");
                QuotaInfo info = PostQuotaAction(account, cookie, id);
                if (info != null) return info;
                // action_id 可能随站点发版失效：抓首页 JS 找新 id 再试一次
                string fresh = DiscoverQuotaActionId(account, cookie);
                if (!string.IsNullOrEmpty(fresh) && fresh != id)
                {
                    _quotaActionId = fresh;
                    App.Set(_settings, "quota_action_id", fresh);
                    App.SaveSettings(_settings);
                    QuotaLog(account, "action_id 已自愈更新");
                    info = PostQuotaAction(account, cookie, fresh);
                    if (info != null) return info;
                }
                else if (!string.IsNullOrEmpty(fresh))
                {
                    QuotaLog(account, "自愈抓到的 action_id 与当前相同，接口仍拒绝");
                }
                return new QuotaInfo
                {
                    Account = account,
                    Error = "接口没返回额度（可能登录过期或接口变更）",
                    FetchedAt = DateTime.Now
                };
            }
            catch (Exception ex)
            {
                QuotaLog(account, "取额度失败：" + ex.GetType().Name + " " + ex.Message);
                return new QuotaInfo
                {
                    Account = account,
                    Error = "请求失败（核心或网络不通）",
                    FetchedAt = DateTime.Now
                };
            }
        }

        HttpClient QuotaHttpClient()
        {
            var h = new HttpClientHandler();
            h.UseProxy = true;
            h.Proxy = new WebProxy("http://127.0.0.1:" + App.CorePort);
            h.UseCookies = false;
            h.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            var c = new HttpClient(h);
            c.Timeout = TimeSpan.FromSeconds(15);
            return c;
        }

        void AddQuotaHeaders(HttpRequestMessage req, string cookie)
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("Origin", QuotaBaseUrl);
            req.Headers.TryAddWithoutValidation("Referer", QuotaBaseUrl + "/");
            req.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36");
            // 浏览器头补齐（v39）：缺 sec-ch-ua/sec-fetch 时接口回 403（真机实锤）
            req.Headers.TryAddWithoutValidation("sec-ch-ua",
                "\"Chromium\";v=\"136\", \"Google Chrome\";v=\"136\", \"Not.A/Brand\";v=\"99\"");
            req.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
            req.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
            req.Headers.TryAddWithoutValidation("sec-fetch-site", "same-origin");
            req.Headers.TryAddWithoutValidation("sec-fetch-mode", "cors");
            req.Headers.TryAddWithoutValidation("sec-fetch-dest", "empty");
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        }

        QuotaInfo PostQuotaAction(string account, string cookie, string actionId)
        {
            using (HttpClient c = QuotaHttpClient())
            using (var req = new HttpRequestMessage(HttpMethod.Post, QuotaBaseUrl + "/"))
            {
                AddQuotaHeaders(req, cookie);
                req.Headers.TryAddWithoutValidation("Accept", "text/x-component");
                req.Headers.TryAddWithoutValidation("next-action", actionId);
                req.Content = new StringContent("[{\"includeAgreement\":true}]",
                    Encoding.UTF8, "text/plain");
                using (HttpResponseMessage resp = c.SendAsync(req).GetAwaiter().GetResult())
                {
                    string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!resp.IsSuccessStatusCode)
                    {
                        string snippet = body == null ? "" : body.Replace("\r", " ").Replace("\n", " ");
                        if (snippet.Length > 200) snippet = snippet.Substring(0, 200);
                        QuotaLog(account, "额度接口 HTTP " + (int)resp.StatusCode
                            + " 响应：" + snippet);
                        return null;
                    }
                    return ParseQuotaResponse(body, account);
                }
            }
        }

        string DiscoverQuotaActionId(string account, string cookie)
        {
            try
            {
                using (HttpClient c = QuotaHttpClient())
                {
                    string html;
                    using (var req = new HttpRequestMessage(HttpMethod.Get, QuotaBaseUrl + "/"))
                    {
                        AddQuotaHeaders(req, cookie);
                        req.Headers.TryAddWithoutValidation("Accept", "text/html");
                        using (HttpResponseMessage resp = c.SendAsync(req).GetAwaiter().GetResult())
                        {
                            html = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            QuotaLog(account, "自愈抓首页 HTTP " + (int)resp.StatusCode
                                + " 长度 " + (html == null ? 0 : html.Length));
                            if (string.IsNullOrEmpty(html)) return null;
                        }
                    }
                    string inHtml = ExtractQuotaActionId(html);
                    if (!string.IsNullOrEmpty(inHtml))
                    {
                        QuotaLog(account, "自愈在首页 HTML 找到 action_id="
                            + inHtml.Substring(0, Math.Min(8, inHtml.Length)) + "…");
                        return inHtml;
                    }
                    List<string> paths = ExtractScriptPaths(html);
                    QuotaLog(account, "自愈候选 JS " + paths.Count + " 个");
                    foreach (string path in paths)
                    {
                        try
                        {
                            using (var req = new HttpRequestMessage(HttpMethod.Get, QuotaBaseUrl + path))
                            {
                                AddQuotaHeaders(req, cookie);
                                using (HttpResponseMessage resp = c.SendAsync(req).GetAwaiter().GetResult())
                                {
                                    if (!resp.IsSuccessStatusCode) continue;
                                    string js = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                                    string id = ExtractQuotaActionId(js);
                                    if (!string.IsNullOrEmpty(id))
                                    {
                                        QuotaLog(account, "自愈在 " + path + " 找到 action_id="
                                            + id.Substring(0, Math.Min(8, id.Length)) + "…");
                                        return id;
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                    QuotaLog(account, "自愈没找到 fetchSubscriptionAction 的 action_id");
                }
            }
            catch (Exception ex)
            {
                QuotaLog(account, "自愈异常 " + ex.GetType().Name + " " + ex.Message);
            }
            return null;
        }

        internal static List<string> ExtractScriptPaths(string html)
        {
            var paths = new List<string>();
            if (string.IsNullOrEmpty(html)) return paths;
            int pos = 0;
            while (pos < html.Length && paths.Count < 40)
            {
                int idx = html.IndexOf("/_next/static/", pos, StringComparison.Ordinal);
                if (idx < 0) break;
                int end = idx;
                while (end < html.Length && html[end] != '"' && html[end] != '\'')
                    end++;
                string path = html.Substring(idx, end - idx);
                if (path.EndsWith(".js") && !paths.Contains(path)) paths.Add(path);
                pos = end;
            }
            return paths;
        }

        internal static string ExtractQuotaActionId(string js)
        {
            if (string.IsNullOrEmpty(js)) return null;
            int pos = js.IndexOf("fetchSubscriptionAction", StringComparison.Ordinal);
            if (pos < 0) return null;
            int start = Math.Max(0, pos - 220);
            string slice = js.Substring(start, pos - start);
            int refIdx = slice.LastIndexOf("createServerReference", StringComparison.Ordinal);
            if (refIdx > 0) slice = slice.Substring(refIdx);
            string[] parts = slice.Split('"');
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                string p = parts[i];
                if (p.Length < 32 || p.Length > 64) continue;
                bool hex = true;
                foreach (char ch in p)
                {
                    if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
                    { hex = false; break; }
                }
                if (hex) return p;
            }
            return null;
        }

        // RSC 文本流：每行「序号:JSON」，逐行解析后递归找 subscription 节点
        internal static QuotaInfo ParseQuotaResponse(string body, string account)
        {
            if (string.IsNullOrEmpty(body)) return null;
            foreach (string line in body.Split('\n'))
            {
                string t = line.Trim();
                int brace = t.IndexOf('{');
                int bracket = t.IndexOf('[');
                int start = brace < 0 ? bracket : bracket < 0 ? brace : Math.Min(brace, bracket);
                if (start < 0) continue;
                JToken tok;
                try { tok = JToken.Parse(t.Substring(start)); }
                catch { continue; }
                QuotaInfo info = FindQuotaInValue(tok, account, 0);
                if (info != null) return info;
            }
            return null;
        }

        static QuotaInfo FindQuotaInValue(JToken tok, string account, int depth)
        {
            if (tok == null || depth > 6) return null;
            JObject obj = tok as JObject;
            if (obj != null)
            {
                JObject sub = obj["subscription"] as JObject;
                if (sub != null && sub["usage"] is JObject)
                {
                    QuotaInfo hit = MapQuota(sub, account);
                    if (hit != null) return hit;
                }
                if (obj["usage"] is JObject)
                {
                    QuotaInfo hit = MapQuota(obj, account);
                    if (hit != null) return hit;
                }
                foreach (JProperty p in obj.Properties())
                {
                    QuotaInfo hit = FindQuotaInValue(p.Value, account, depth + 1);
                    if (hit != null) return hit;
                }
            }
            JArray arr = tok as JArray;
            if (arr != null)
            {
                foreach (JToken child in arr)
                {
                    QuotaInfo hit = FindQuotaInValue(child, account, depth + 1);
                    if (hit != null) return hit;
                }
            }
            return null;
        }

        static double? QuotaNum(JObject o, params string[] keys)
        {
            foreach (string k in keys)
            {
                JToken t = o[k];
                if (t == null) continue;
                if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return (double)t;
                double v;
                if (t.Type == JTokenType.String
                    && double.TryParse((string)t, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out v))
                    return v;
            }
            return null;
        }

        static string QuotaStr(JObject o, params string[] keys)
        {
            foreach (string k in keys)
            {
                JToken t = o[k];
                if (t != null && t.Type == JTokenType.String)
                {
                    string s = ((string)t).Trim();
                    if (s.Length > 0) return s;
                }
            }
            return null;
        }

        static QuotaInfo MapQuota(JObject s, string account)
        {
            JObject u = s["usage"] as JObject;
            if (u == null) return null;
            bool hasKeys = u["state"] != null || u["percentUsed"] != null || u["percent_used"] != null
                || u["quotaStatus"] != null || u["quota_status"] != null;
            if (!hasKeys) return null;
            var info = new QuotaInfo();
            info.Account = account;
            info.FetchedAt = DateTime.Now;
            info.State = QuotaStr(u, "state");
            info.QuotaStatus = QuotaStr(u, "quotaStatus", "quota_status");
            string subType = QuotaStr(s, "subscriptionType", "subscription_type");
            JObject tier = s["tier"] as JObject;
            info.Plan = QuotaStr(s, "usageRowLabel", "usage_row_label")
                ?? (tier == null ? null : QuotaStr(tier, "name"))
                ?? (subType == "PAID" ? "订阅版"
                    : subType == "COMPLIMENTARY" ? "赠送版"
                    : subType == "FREE" ? "免费版" : "基础额度");
            if (info.State == "UNLIMITED") info.Unlimited = true;
            else
            {
                double? pct = QuotaNum(u, "percentUsed", "percent_used");
                if (pct.HasValue && !double.IsNaN(pct.Value) && !double.IsInfinity(pct.Value))
                {
                    int used = (int)Math.Round(pct.Value);
                    if (used < 0) used = 0;
                    if (used > 100) used = 100;
                    info.Remaining = 100 - used;
                }
                else if (info.QuotaStatus == "DEPLETED") info.Remaining = 0;
                else info.Error = "响应里没有额度百分比";
            }
            double? resets = QuotaNum(u, "resetsAt", "resets_at");
            if (resets.HasValue && resets.Value > 1000000000)
            {
                double secs = resets.Value > 100000000000 ? resets.Value / 1000.0 : resets.Value;
                info.ResetsAt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .AddSeconds(secs).ToLocalTime();
            }
            info.TopupBalance = QuotaNum(s, "topupBalance", "topup_balance");
            info.TopupTotal = QuotaNum(s, "topupTotal", "topup_total");
            return info;
        }

        void PollLine()
        {
            if (_lineState.Busy || !App.CoreInUse) return;
            _lineState.Busy = true;
            Task.Run(delegate ()
            {
                try
                {
                    Tuple<string, JObject> g = GetMainGroup();
                    if (g.Item1 == null) return;
                    string gname = g.Item1;
                    JObject ginfo = g.Item2;
                    JToken nowTok = ginfo["now"];
                    string now = nowTok == null ? "" : (string)nowTok;
                    if (now.Length == 0) return;
                    string locked = App.GetStr(_settings, "locked_region", "");
                    if (locked.Length > 0 && App.GetBool(_settings, "auto_failover", true))
                    {
                        // now 是嵌套组、叶子地区认不出、或地区不符，都算跑偏（v31 只认地区不符，
                        // now 落到「自动选择」组时地区为 null，守卫装看不见，出口跳日本）
                        string leaf;
                        if (LineDrifted(now, locked, out leaf))
                        {
                            _lineState.Mis++;
                            if (_lineState.Mis >= 2)
                            {
                                _lineState.Mis = 0;
                                Tuple<string, int> best = CorrectionTarget(gname, ginfo["all"] as JArray, now, locked);
                                if (best != null)
                                {
                                    SwitchLine(gname, best.Item1);
                                    SetLine(best.Item2 > 0 ? best.Item1 + " " + best.Item2 + "ms" : best.Item1);
                                    ShowStatus("线路跑出锁定地区，已切回「" + locked + "」：" + best.Item1, 15000);
                                    return;
                                }
                                ShowStatus("锁定地区「" + locked + "」无可用线路，保持当前线路不跨区", 15000);
                            }
                        }
                        else _lineState.Mis = 0;
                    }
                    DateTime nowTime = DateTime.Now;
                    if (now != _lineState.Name)
                    {
                        _lineState.Name = now;
                        int? d = Regions.NodeDelay(now);
                        _lineState.DelayT = nowTime;
                        SetLine(d != null ? now + " " + d + "ms" : now);
                    }
                    else if ((nowTime - _lineState.DelayT).TotalSeconds > 30)
                    {
                        int? d = Regions.NodeDelay(now);
                        _lineState.DelayT = nowTime;
                        if (d != null) SetLine(now + " " + d + "ms");
                    }
                }
                catch { }
                finally { _lineState.Busy = false; }
            });
        }

        void GuardTick()
        {
            if (App.ProxyBlocked && App.GetBool(_settings, "use_local_proxy", false)
                && !_guard.AutoSwitched && !_guard.ReviveBusy)
            {
                _guard.ReviveBusy = true;
                Task.Run(delegate ()
                {
                    try
                    {
                        string cand = ProxyCore.AutoProxyUrl();
                        if ((cand.Length > 0 && ProxyCore.ProbeWorks(cand)) || ProxyCore.ProbeWorks(""))
                        {
                            _guard.AutoSwitched = true;
                            BeginInvoke(new Action(delegate { Revive(); }));
                        }
                    }
                    catch { }
                    finally { _guard.ReviveBusy = false; }
                });
            }
            if (App.RefreshDone && App.RefreshOk == false && !_guard.RefreshNoted)
            {
                _guard.RefreshNoted = true;
                ShowStatus("订阅自动更新失败，已继续用旧配置；可到「代理设置」手动更新", 20000);
            }
            DateTime now = DateTime.Now;
            foreach (KeyValuePair<WebView2, LoadState> kv in _loadStates)
            {
                LoadState st = kv.Value;
                if (st.Since != DateTime.MinValue && (now - st.Since).TotalSeconds > 45 && st.Retries < 2)
                {
                    st.Retries++;
                    st.Since = DateTime.MinValue;
                    try { kv.Key.Reload(); } catch { }
                }
            }
            if (_guard.Busy || !App.GetBool(_settings, "core_enabled", true)) return;
            _guard.Busy = true;
            Task.Run(delegate ()
            {
                try
                {
                    if (!File.Exists(Path.Combine(App.CoreDir(), "config.yaml"))) return;
                    if (ProxyCore.CoreAlive()) { _guard.Fails = 0; return; }
                    if (_guard.Fails >= 3) return;
                    if (ProxyCore.StartCore())
                    {
                        _guard.Fails = 0;
                        ShowStatus("核心曾中断，已自动重启", 15000);
                        BeginInvoke(new Action(delegate
                        {
                            foreach (WebView2 v in _views.Values)
                            {
                                try { v.Reload(); } catch { }
                            }
                        }));
                    }
                    else
                    {
                        _guard.Fails++;
                        if (_guard.Fails == 3)
                            ShowStatus("核心多次重启失败，请看 Muse数据\\代理核心\\core.log", 15000);
                    }
                }
                catch { }
                finally { _guard.Busy = false; }
            });
        }

        void SpaceCheck()
        {
            try
            {
                DriveInfo d = new DriveInfo(Path.GetPathRoot(App.BaseDir()));
                if (d.AvailableFreeSpace < 500L * 1024 * 1024)
                    ShowStatus("磁盘空间不足（剩 " + (d.AvailableFreeSpace / 1024 / 1024) + " MB），账号数据可能存不下，先清点空间", 20000);
            }
            catch { }
        }

        // WebView2 运行时清不了“仅 HTTP 缓存”（清全部会把登录也清掉），所以超限只提示并记个标记，
        // 下次启动前直接删缓存文件夹（与 py 启动时删文件夹的行为一致）。
        void CacheCheck()
        {
            Task.Run(delegate ()
            {
                foreach (string n in _accounts)
                {
                    string cdir = Path.Combine(App.DataRoot(), n, "缓存");
                    try
                    {
                        if (Directory.Exists(cdir) && App.DirSize(cdir) > App.CacheLimit)
                        {
                            try { File.WriteAllText(Path.Combine(App.DataRoot(), n, "清缓存.txt"), ""); } catch { }
                            ShowStatus("账号「" + n + "」缓存超 1.5 GB，已自动清理（不影响登录）", 12000);
                        }
                    }
                    catch { }
                }
            });
        }

        void TrafficWorker()
        {
            while (!IsDisposed)
            {
                try
                {
                    if (!ProxyCore.CoreAlive()) { Thread.Sleep(3000); continue; }
                    using (var c = new HttpClient())
                    {
                        c.Timeout = TimeSpan.FromSeconds(15);
                        c.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + App.CoreSecret);
                        using (var stream = c.GetStreamAsync("http://127.0.0.1:" + App.CtrlPort + "/traffic").GetAwaiter().GetResult())
                        using (var rd = new StreamReader(stream, Encoding.UTF8))
                        {
                            string line;
                            while (!IsDisposed && (line = rd.ReadLine()) != null)
                            {
                                try
                                {
                                    JObject d = JObject.Parse(line);
                                    long down = d["down"] == null ? 0 : (long)d["down"];
                                    long up = d["up"] == null ? 0 : (long)d["up"];
                                    string text = "↓" + App.FmtRate(down).Replace(" ", "") + " ↑" + App.FmtRate(up).Replace(" ", "");
                                    BeginInvoke(new Action(delegate { _speedLabel.Text = text; }));
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { Thread.Sleep(3000); }
            }
        }

        void PrewarmNext(int idx)
        {
            if (idx >= _accounts.Count) return;
            string name = _accounts[idx];
            if (!_views.ContainsKey(name)) CreateViewAsync(name);
            App.OneShot(2500, delegate { PrewarmNext(idx + 1); });
        }
    }
}
