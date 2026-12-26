using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json.Linq;

namespace Muse
{
    // 多号群聊窗口（v42 增量模块，独立文件，摘掉顶栏「群聊」入口即回退）
    // 形态：独立窗口发布任务；每号一个隐藏工位视图（同账号环境、专用对话）后台执行；
    // 模式：全员回答（独立）/ @点名 / 联动接龙（带群记录转述）；主聊=额度择优、后发言汇总。
    public class GroupChatForm : Form
    {
        readonly MainForm _main;
        readonly List<string> _members = new List<string>();
        readonly Dictionary<string, WebView2> _stations = new Dictionary<string, WebView2>();
        readonly Dictionary<string, bool> _stationReady = new Dictionary<string, bool>();
        readonly List<KeyValuePair<string, string>> _transcript =
            new List<KeyValuePair<string, string>>();
        readonly Dictionary<string, CheckBox> _memberChecks =
            new Dictionary<string, CheckBox>();

        RichTextBox _log;
        TextBox _input;
        ComboBox _mode;
        CheckBox _rolesOn;
        Label _leadLabel;
        Button _sendBtn;
        Panel _stationHost;
        bool _busy;

        static readonly Color[] MemberColors =
        {
            Color.FromArgb(0, 120, 215), Color.FromArgb(192, 57, 43),
            Color.FromArgb(39, 174, 96), Color.FromArgb(142, 68, 173),
            Color.FromArgb(211, 84, 0), Color.FromArgb(0, 128, 128),
            Color.FromArgb(180, 0, 90), Color.FromArgb(90, 90, 90)
        };

        public GroupChatForm(MainForm main)
        {
            _main = main;
            _members = main.GroupAccounts();
            Text = "多号群聊";
            Width = 860;
            Height = 640;
            StartPosition = FormStartPosition.CenterParent;

            var top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 74;
            top.BackColor = Color.FromArgb(247, 247, 247);

            var memberBar = new FlowLayoutPanel();
            memberBar.Dock = DockStyle.Top;
            memberBar.Height = 34;
            memberBar.Padding = new Padding(8, 6, 8, 0);
            foreach (string acc in _members)
            {
                string a = acc;
                var cb = new CheckBox();
                cb.Text = main.DisplayName(a);
                cb.Checked = true;
                cb.AutoSize = true;
                cb.ForeColor = ColorOf(a);
                cb.Margin = new Padding(0, 2, 14, 0);
                var menu = new ContextMenuStrip();
                var miRole = new ToolStripMenuItem("设置角色卡");
                miRole.Click += delegate
                {
                    string cur = _main.GroupRole(a);
                    string role = MainForm.Prompt("角色卡 - " + _main.DisplayName(a),
                        "角色（如：挑刺的/算账的/出主意的，留空清除）", cur);
                    if (role != null)
                    {
                        _main.SetGroupRole(a, role.Trim());
                        AppendSys(_main.DisplayName(a) + " 角色卡"
                            + (role.Trim().Length > 0 ? "已设：" + role.Trim() : "已清除"));
                    }
                };
                menu.Items.Add(miRole);
                cb.ContextMenuStrip = menu;
                _memberChecks[a] = cb;
                memberBar.Controls.Add(cb);
            }

            var optBar = new FlowLayoutPanel();
            optBar.Dock = DockStyle.Fill;
            optBar.Padding = new Padding(8, 4, 8, 0);
            _mode = new ComboBox();
            _mode.DropDownStyle = ComboBoxStyle.DropDownList;
            _mode.Items.AddRange(new object[] { "全员回答（独立）", "@点名", "联动接龙（共享）" });
            _mode.SelectedIndex = 0;
            _mode.Width = 170;
            optBar.Controls.Add(_mode);
            _rolesOn = new CheckBox();
            _rolesOn.Text = "启用角色卡";
            _rolesOn.Checked = main.GroupRolesEnabled;
            _rolesOn.AutoSize = true;
            _rolesOn.Margin = new Padding(14, 4, 0, 0);
            _rolesOn.CheckedChanged += delegate { _main.GroupRolesEnabled = _rolesOn.Checked; };
            optBar.Controls.Add(_rolesOn);
            _leadLabel = new Label();
            _leadLabel.AutoSize = true;
            _leadLabel.Margin = new Padding(18, 5, 0, 0);
            _leadLabel.ForeColor = Color.FromArgb(110, 110, 110);
            optBar.Controls.Add(_leadLabel);

            top.Controls.Add(optBar);
            top.Controls.Add(memberBar);

            var bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 92;
            _input = new TextBox();
            _input.Multiline = true;
            _input.Dock = DockStyle.Fill;
            _input.Font = new Font(Font.FontFamily, 10.5f);
            _sendBtn = new Button();
            _sendBtn.Text = "发送";
            _sendBtn.Dock = DockStyle.Right;
            _sendBtn.Width = 96;
            _sendBtn.Click += delegate { OnSend(); };
            bottom.Controls.Add(_input);
            bottom.Controls.Add(_sendBtn);

            _log = new RichTextBox();
            _log.Dock = DockStyle.Fill;
            _log.ReadOnly = true;
            _log.Font = new Font(Font.FontFamily, 10.5f);
            _log.BackColor = Color.White;

            _stationHost = new Panel();
            _stationHost.Dock = DockStyle.Bottom;
            _stationHost.Height = 1;

            Controls.Add(_log);
            Controls.Add(bottom);
            Controls.Add(top);
            Controls.Add(_stationHost);

            UpdateLeadLabel();
            AppendSys("群聊就绪。勾选成员、选模式、输入任务点发送。"
                + "主聊由额度剩得最多的号担任，最后发言汇总。"
                + "角色卡：勾「启用角色卡」后生效，成员名上右键设置。");
        }

        Color ColorOf(string account)
        {
            int i = _members.IndexOf(account);
            if (i < 0) i = 0;
            return MemberColors[i % MemberColors.Length];
        }

        string PickLead(List<string> targets)
        {
            string best = null;
            int bestQ = -2;
            foreach (string a in targets)
            {
                int q = _main.GroupQuotaRemaining(a);
                if (q > bestQ) { bestQ = q; best = a; }
            }
            return best;
        }

        void UpdateLeadLabel()
        {
            List<string> targets = CheckedMembers();
            string lead = targets.Count > 0 ? PickLead(targets) : null;
            _leadLabel.Text = lead == null ? "" :
                "本轮主聊：" + _main.DisplayName(lead) + "（额度择优，最后汇总）";
        }

        List<string> CheckedMembers()
        {
            var list = new List<string>();
            foreach (string a in _members)
            {
                CheckBox cb;
                if (_memberChecks.TryGetValue(a, out cb) && cb.Checked) list.Add(a);
            }
            return list;
        }

        void AppendSys(string text)
        {
            AppendLine("系统", text, Color.FromArgb(130, 130, 130));
        }

        void AppendLine(string who, string text, Color color)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(delegate { AppendLine(who, text, color); }));
                return;
            }
            _log.SelectionStart = _log.TextLength;
            _log.SelectionColor = color;
            _log.SelectionFont = new Font(_log.Font, FontStyle.Bold);
            _log.AppendText(who + "：");
            _log.SelectionColor = Color.Black;
            _log.SelectionFont = _log.Font;
            _log.AppendText(text + "\r\n\r\n");
            _log.ScrollToCaret();
        }

        void GroupLog(string account, string msg)
        {
            try
            {
                string dir = Path.Combine(App.DataRoot(), "代理核心");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "群聊.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ["
                    + _main.DisplayName(account) + "] " + msg + "\r\n",
                    new UTF8Encoding(false));
            }
            catch { }
        }

        string RolePrefix(string account)
        {
            if (!_rolesOn.Checked) return "";
            string role = _main.GroupRole(account);
            if (role.Length == 0) return "";
            return "你在群聊中的角色是：" + role + "。请按这个角色发言。\r\n";
        }

        string TranscriptText(int lastN)
        {
            var sb = new StringBuilder();
            int start = Math.Max(0, _transcript.Count - lastN);
            for (int i = start; i < _transcript.Count; i++)
                sb.Append(_transcript[i].Key).Append("：")
                  .Append(_transcript[i].Value).Append("\r\n");
            return sb.ToString();
        }

        void OnSend()
        {
            if (_busy) { AppendSys("上一轮还在跑，等它结束。"); return; }
            string task = _input.Text.Trim();
            if (task.Length == 0) return;
            List<string> targets = CheckedMembers();
            if (targets.Count == 0) { AppendSys("先勾选至少一个成员。"); return; }
            int mode = _mode.SelectedIndex;
            if (mode == 1 && targets.Count > 1)
            {
                AppendSys("@点名模式只勾一个成员。");
                return;
            }
            _input.Text = "";
            _busy = true;
            _sendBtn.Enabled = false;
            AppendLine("大王", task, Color.Black);
            _transcript.Add(new KeyValuePair<string, string>("大王", task));
            string lead = PickLead(targets);
            UpdateLeadLabel();
            if (mode == 2)
                RunLinked(targets, lead, task, 0);
            else
                RunParallel(targets, lead, task, mode == 1);
        }

        void FinishRound()
        {
            _busy = false;
            _sendBtn.Enabled = true;
            UpdateLeadLabel();
        }

        // 全员/@点名：各号独立作答（不带群记录），主聊最后汇总（单人时不汇总）
        void RunParallel(List<string> targets, string lead, string task, bool single)
        {
            int pending = targets.Count;
            foreach (string acc in targets)
            {
                string a = acc;
                string prompt = RolePrefix(a) + task;
                Dispatch(a, prompt, delegate (string reply, string err)
                {
                    if (err != null)
                        AppendSys(_main.DisplayName(a) + " 失败：" + err);
                    else
                    {
                        AppendLine(_main.DisplayName(a), reply, ColorOf(a));
                        _transcript.Add(new KeyValuePair<string, string>(
                            _main.DisplayName(a), reply));
                    }
                    pending--;
                    if (pending == 0)
                    {
                        if (!single && targets.Count > 1 && lead != null)
                            RunLeadSummary(lead, task);
                        else
                            FinishRound();
                    }
                });
            }
        }

        // 联动接龙：依次发言，每人带最近 10 条群记录；主聊排最后汇总
        void RunLinked(List<string> targets, string lead, string task, int idx)
        {
            var order = new List<string>(targets);
            if (lead != null && order.Contains(lead))
            {
                order.Remove(lead);
                order.Add(lead);
            }
            if (idx >= order.Count) { FinishRound(); return; }
            string a = order[idx];
            bool isLead = a == lead;
            string prompt = RolePrefix(a)
                + "你在一个群聊里，成员有大王和多个助手。以下是最近的对话：\r\n"
                + TranscriptText(10)
                + (isLead
                    ? "你是本轮主聊，请综合大家的发言给出结论：共识、分歧和最终建议。"
                    : "现在轮到你发言，请针对上面的想法回应，不要重复已有观点。");
            Dispatch(a, prompt, delegate (string reply, string err)
            {
                if (err != null)
                    AppendSys(_main.DisplayName(a) + " 失败：" + err);
                else
                {
                    AppendLine(_main.DisplayName(a) + (isLead ? "（主聊汇总）" : ""),
                        reply, ColorOf(a));
                    _transcript.Add(new KeyValuePair<string, string>(
                        _main.DisplayName(a), reply));
                }
                App.OneShot(800 + (idx * 137) % 900, delegate
                {
                    RunLinked(targets, lead, task, idx + 1);
                });
            });
        }

        void RunLeadSummary(string lead, string task)
        {
            string prompt = RolePrefix(lead)
                + "你在一个群聊里，是本轮主聊。任务是：" + task + "\r\n"
                + "以下是成员们的发言：\r\n" + TranscriptText(10)
                + "请综合大家的发言给出结论：共识、分歧和最终建议。";
            Dispatch(lead, prompt, delegate (string reply, string err)
            {
                if (err != null)
                    AppendSys(_main.DisplayName(lead) + " 汇总失败：" + err);
                else
                {
                    AppendLine(_main.DisplayName(lead) + "（主聊汇总）",
                        reply, ColorOf(lead));
                    _transcript.Add(new KeyValuePair<string, string>(
                        _main.DisplayName(lead), reply));
                }
                FinishRound();
            });
        }

        // 工位视图：隐藏的第二视图，同账号环境，专用对话接群任务
        void EnsureStation(string account, Action<WebView2, string> done)
        {
            WebView2 existing;
            if (_stations.TryGetValue(account, out existing) && existing != null
                && _stationReady.ContainsKey(account) && _stationReady[account])
            {
                done(existing, null);
                return;
            }
            _main.GroupEnsureEnv(account, delegate (CoreWebView2Environment env)
            {
                if (env == null) { done(null, "环境初始化失败"); return; }
                var view = new WebView2();
                view.Width = 800;
                view.Height = 600;
                _stationHost.Controls.Add(view);
                _stations[account] = view;
                view.EnsureCoreWebView2Async(env).ContinueWith(
                    delegate (System.Threading.Tasks.Task t)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (t.IsFaulted) { done(null, "工位视图初始化失败"); return; }
                            CoreWebView2 core = view.CoreWebView2;
                            core.Settings.AreDefaultContextMenusEnabled = false;
                            EventHandler<CoreWebView2NavigationCompletedEventArgs> handler = null;
                            handler = delegate (object s,
                                CoreWebView2NavigationCompletedEventArgs e)
                            {
                                core.NavigationCompleted -= handler;
                                // 尝试新开一条专用对话，避免污染日常对话
                                core.ExecuteScriptAsync(NewChatScript())
                                    .ContinueWith(delegate (System.Threading.Tasks.Task<string> t2)
                                    {
                                        BeginInvoke(new Action(delegate
                                        {
                                            string r = null;
                                            try { r = t2.Result; } catch { }
                                            GroupLog(account, "工位就绪，新开对话结果 " + (r ?? "null"));
                                            App.OneShot(2500, delegate
                                            {
                                                _stationReady[account] = true;
                                                done(view, null);
                                            });
                                        }));
                                    });
                            };
                            core.NavigationCompleted += handler;
                            core.Navigate("https://muse.ai");
                        }));
                    });
            });
        }

        static string NewChatScript()
        {
            return "(function(){try{var els=document.querySelectorAll('button,a');"
                + "for(var i=0;i<els.length;i++){var t=(els[i].getAttribute('aria-label')||'')"
                + "+(els[i].title||'')+(els[i].textContent||'');"
                + "if(/new chat|新建|新对话|新聊天/i.test(t)){els[i].click();return 'clicked';}}"
                + "return 'not-found';}catch(e){return 'err:'+e;}})()";
        }

        void Dispatch(string account, string prompt, Action<string, string> done)
        {
            EnsureStation(account, delegate (WebView2 view, string err)
            {
                if (err != null) { done(null, err); return; }
                SendAndRead(account, view.CoreWebView2, prompt, done);
            });
        }

        void SendAndRead(string account, CoreWebView2 core, string prompt,
            Action<string, string> done)
        {
            string beforeScript = "document.body?document.body.innerText.length:0";
            core.ExecuteScriptAsync(beforeScript).ContinueWith(
                delegate (System.Threading.Tasks.Task<string> t)
                {
                    BeginInvoke(new Action(delegate
                    {
                        int before = 0;
                        try { before = int.Parse(t.Result); } catch { }
                        string fill = FillScript(prompt);
                        core.ExecuteScriptAsync(fill).ContinueWith(
                            delegate (System.Threading.Tasks.Task<string> t2)
                            {
                                BeginInvoke(new Action(delegate
                                {
                                    string r = null;
                                    try { r = t2.Result; } catch { }
                                    GroupLog(account, "填输入框结果 " + (r ?? "null"));
                                    if (r == null || r.IndexOf("filled") < 0)
                                    {
                                        done(null, "找不到输入框（可能掉登录，去该号页面看）");
                                        return;
                                    }
                                    App.OneShot(400, delegate
                                    {
                                        core.ExecuteScriptAsync(ClickSendScript())
                                            .ContinueWith(delegate (System.Threading.Tasks.Task<string> t3)
                                            {
                                                BeginInvoke(new Action(delegate
                                                {
                                                    string r3 = null;
                                                    try { r3 = t3.Result; } catch { }
                                                    GroupLog(account, "点发送结果 " + (r3 ?? "null"));
                                                    PollReply(account, core, before, prompt,
                                                        0, "", 0, done);
                                                }));
                                            });
                                    });
                                }));
                            });
                    }));
                });
        }

        static string FillScript(string text)
        {
            string json = new JValue(text).ToString(Newtonsoft.Json.Formatting.None);
            return "(function(){try{var el=document.querySelector('textarea')"
                + "||document.querySelector('[contenteditable=\"true\"]');"
                + "if(!el)return 'no-input';el.focus();"
                + "if(el.tagName==='TEXTAREA'){"
                + "var s=Object.getOwnPropertyDescriptor("
                + "window.HTMLTextAreaElement.prototype,'value').set;"
                + "s.call(el," + json + ");}"
                + "else{el.textContent=" + json + ";}"
                + "el.dispatchEvent(new Event('input',{bubbles:true}));"
                + "return 'filled';}catch(e){return 'err:'+e;}})()";
        }

        static string ClickSendScript()
        {
            return "(function(){try{var els=document.querySelectorAll('button');"
                + "for(var i=0;i<els.length;i++){var t=(els[i].getAttribute('aria-label')||'')"
                + "+(els[i].title||'');"
                + "if(/send|发送/i.test(t)&&!els[i].disabled){els[i].click();return 'clicked';}}"
                + "var el=document.querySelector('textarea')"
                + "||document.querySelector('[contenteditable=\"true\"]');"
                + "if(el){el.dispatchEvent(new KeyboardEvent('keydown',"
                + "{key:'Enter',code:'Enter',bubbles:true}));return 'enter';}"
                + "return 'no-send';}catch(e){return 'err:'+e;}})()";
        }

        void PollReply(string account, CoreWebView2 core, int before, string prompt,
            int tries, string lastDelta, int stable, Action<string, string> done)
        {
            if (tries > 160)
            {
                GroupLog(account, "等回复超时");
                done(null, "等回复超时（120秒）");
                return;
            }
            core.ExecuteScriptAsync(
                "document.body?document.body.innerText:''")
                .ContinueWith(delegate (System.Threading.Tasks.Task<string> t)
                {
                    BeginInvoke(new Action(delegate
                    {
                        string text = "";
                        try
                        {
                            JToken tok = JToken.Parse(t.Result ?? "\"\"");
                            text = tok.Type == JTokenType.String ? (string)tok : "";
                        }
                        catch { }
                        string delta = text.Length > before
                            ? text.Substring(before) : "";
                        bool generating = delta.IndexOf("停止") >= 0
                            || delta.IndexOf("Stop") >= 0;
                        int newStable = delta == lastDelta && delta.Length > 0
                            ? stable + 1 : 0;
                        if (delta.Length > 0 && newStable >= 4 && !generating)
                        {
                            string reply = CleanReply(delta, prompt);
                            GroupLog(account, "回复完成，增量 " + delta.Length
                                + " 字，清理后 " + reply.Length + " 字");
                            if (reply.Length == 0)
                                done(null, "回复抓取为空（详情见群聊.log）");
                            else
                                done(reply, null);
                            return;
                        }
                        App.OneShot(750, delegate
                        {
                            PollReply(account, core, before, prompt,
                                tries + 1, delta, newStable, done);
                        });
                    }));
                });
        }

        static string CleanReply(string delta, string prompt)
        {
            string s = delta;
            // 去掉提示词回显（取提示词首行匹配段）
            string head = prompt.Length > 40 ? prompt.Substring(0, 40) : prompt;
            int idx = s.IndexOf(head);
            if (idx >= 0)
            {
                int end = s.IndexOf("\n", idx + head.Length);
                // 提示词多行时整段可能回显，粗略跳到提示词尾行之后
                string tail = prompt.Length > 40
                    ? prompt.Substring(prompt.Length - 40) : prompt;
                int tidx = s.IndexOf(tail, idx);
                if (tidx >= 0) s = s.Substring(tidx + tail.Length);
                else if (end >= 0) s = s.Substring(end);
            }
            var lines = new List<string>();
            foreach (string line in s.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length == 0) continue;
                if (t == "停止" || t == "Stop" || t == "发送" || t == "Send") continue;
                lines.Add(t);
            }
            return string.Join("\r\n", lines.ToArray()).Trim();
        }
    }
}
