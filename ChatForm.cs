using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Runtime.InteropServices;

internal sealed class ChatForm : Form
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int message, IntPtr wParam, string lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint Size;
        public IntPtr Handle;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }
    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO info);
    private const uint FLASHW_STOP = 0;
    private const uint FLASHW_TRAY = 2;
    private const uint FLASHW_TIMERNOFG = 12;

    private HttpClient client;
    private readonly CancellationTokenSource closing = new CancellationTokenSource();
    private readonly SemaphoreSlim requestGate = new SemaphoreSlim(1, 1);
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
    private readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 2000 };
    private readonly Dictionary<string, AgentData> agents = new Dictionary<string, AgentData>();
    private readonly List<MessageRow> messageRows = new List<MessageRow>();
    private readonly Dictionary<long, ConversationDraft> drafts = new Dictionary<long, ConversationDraft>();
    private readonly Dictionary<long, List<PendingAttachment>> attachmentDrafts = new Dictionary<long, List<PendingAttachment>>();
    private readonly Dictionary<string, string> avatarSvgByAgent = new Dictionary<string, string>();
    private readonly Dictionary<string, string> avatarHashByAgent = new Dictionary<string, string>();
    private readonly Dictionary<long, long> conversationSeen = new Dictionary<long, long>();
    private readonly Dictionary<long, long> conversationLatest = new Dictionary<long, long>();
    private readonly HashSet<long> conversationUnread = new HashSet<long>();
    private bool conversationBaselineDone;
    private long lastMessageRevision = -1;
    private readonly string baseTitle = "智能体本地聊天室";
    private int attentionCount;
    private bool attentionFlashing;
    private bool suppressAttention;
    private Panel replyBar;
    private Label replyLabel;
    private Button replyCancelButton;
    private readonly Dictionary<long, ReplyTarget> replyTargets = new Dictionary<long, ReplyTarget>();
    private Panel pinnedBar;
    private Label pinnedLabel;
    private Button pinnedUnpinButton;
    private long pinnedMessageId;
    private TextBox memberFilter;
    private ToolTip memberToolTip;
    private List<AgentData> currentVisibleAgents = new List<AgentData>();
    private Button attachmentButton;
    private ShortcutLabel attachmentLabel;
    private ToolTip attachmentToolTip;
    private Button clearAttachmentButton;
    private Button tasksButton, resultsButton;
    private bool autoDispatch, hasResults;
    private sealed class Discussion
    {
        public long Room, MessageId;
        public string Goal;
        public readonly Stopwatch Age = Stopwatch.StartNew();
    }
    private Discussion discussion;
    private long newestTaskId;
    private Label progressCount, progressTitle, progressSummary, progressReport;
    private Panel progressTrack;
    private long progressTotal, progressDone;
    private Dictionary<string, object> focusTask;
    private bool managedTask, taskSnapshotReady;
    private string fullSummary, compactSummary, queueSummary;
    private int unreadBelow;
    private readonly Color ink = Color.FromArgb(27, 43, 62);
    private readonly Color muted = Color.FromArgb(86, 105, 124);
    private readonly Color green = Color.FromArgb(0, 139, 132);
    private ListView auditList, conversationList, searchResults;
    private TextBox auditFilter;
    private Button auditExportButton;
    private List<string[]> auditRowsAll = new List<string[]>();
    private Form searchDialog;
    private TextBox searchInput;
    private ComboBox searchSender;
    private Label searchEmpty;
    private long searchConversationId;
    private Form taskDialog;
    private ListView taskList;
    private TextBox taskTitleInput;
    private TextBox taskDescriptionInput;
    private TextBox taskNoteInput;
    private Label taskDialogTitle;
    private TextBox taskDetail;
    private Button taskCreateButton;
    private Button taskClaimButton, taskReleaseButton, taskCompleteButton, taskReopenButton, taskAssignButton, taskDeleteButton;
    private long taskDialogConversationId;
    private readonly Dictionary<long, Dictionary<string, object>> taskRowsById = new Dictionary<long, Dictionary<string, object>>();
    private Form auditDialog;
    private Panel memberList;
    private SlimScrollBar memberScroll;
    private Label memberEmpty;
    private Button registrationButton, sendButton, newConversationButton;
    private ComboBox recipientBox;
    private Button commandButton, jumpLatest;
    private TableLayoutPanel chatLayout;
    private TextBox messageInput;
    private HistoryPanel messageHistory;
    private Label groupTitle, groupSubtitle, memberSummary, memberHeading, auditEmpty, statusLabel, errorLabel, connectionLabel;
    private ToolStripMenuItem bulkApproveButton, bulkRevokeButton;
    private readonly Dictionary<string, MemberRow> memberRows = new Dictionary<string, MemberRow>();
    private MemberWheelFilter memberWheelFilter;
    private int memberScrollOffset, memberContentHeight;
    private bool layingOutMembers;
    private int hoverConversationIndex = -1;
    private bool hoverConversationDelete, suppressConversationSelection;
    private Panel loadingOverlay;
    private Label loadingLabel;
    private bool registrationOpen, connected, syncing, mutating, stopping, rendering;
    private long cursor, activeConversationId;
    private int messageCount, conversationCount;
    private bool browsingHistory, loadingHistory;
    private Button olderHistoryButton;
    private string recipientsSignature = "";
    private ListBox mentionList;
    private int mentionStart = -1;
    private bool mentionInserting;
    private bool handingOff;
    private int activeRequests;
    private bool uncertainOperation;
    private int uncertaintyRevision;
    private Button confirmUncertainButton;
    private string restoredWarning;
    private long restoredConversationId;

    public bool HandoffReady { get { return connected && activeConversationId > 0 && !syncing && (restoredConversationId == 0 || restoredConversationId == activeConversationId); } }
    public void HandoffAcknowledged() { restoredConversationId = 0; }
    public void FreezeCandidate() { Enabled = false; }
    public void ActivateCandidate() { Enabled = true; HandoffAcknowledged(); }
    public void CandidateRecoveryAvailable(Func<bool> recover)
    {
        poll.Stop();
        connected = false;
        SetStatus("更新中断 · 候选服务已停止，草稿保留", true);
        foreach (Control control in Controls) control.Enabled = false;
        Enabled = true;
        var button = Identify(new Button { Text = "确认旧窗口已关闭，重试恢复", AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(Math.Max(0, ClientSize.Width - 230), 8) }, "RecoverCandidateButton", "确认旧窗口已关闭，重试恢复");
        button.Click += delegate
        {
            if (MessageBox.Show(this, "请确认旧窗口已关闭，再尝试恢复此窗口。", "恢复草稿", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (recover()) { Controls.Remove(button); button.Dispose(); foreach (Control control in Controls) control.Enabled = true; }
        };
        Controls.Add(button);
        button.BringToFront();
    }
    public void ControllerDisconnected()
    {
        MessageBox.Show(this, "更新控制器已断开，聊天窗口和草稿仍保留；关闭窗口将停止当前服务。", "更新控制器已断开", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    public void ServiceExitedWithDraft()
    {
        connected = false;
        poll.Stop();
        UpdateButtons();
        SetStatus("本地服务已停止 · 草稿仍保留，请先复制保存", true);
        MessageBox.Show(this, "本地服务意外退出。窗口和草稿仍保留，请先复制保存未发送内容；关闭本窗口会丢弃内存草稿。不会自动启动其他进程。", "服务已停止", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static string HandoffString(Dictionary<string, object> state, string key, bool nullable)
    {
        object value;
        if (!state.TryGetValue(key, out value) || (value == null && !nullable) || (value != null && !(value is string)))
            throw new InvalidDataException("交接状态字段无效：" + key);
        return (string)value;
    }

    private static long HandoffInteger(Dictionary<string, object> state, string key)
    {
        object value;
        if (!state.TryGetValue(key, out value) || (!(value is int) && !(value is long)))
            throw new InvalidDataException("交接状态数字字段无效：" + key);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static IEnumerable<Dictionary<string, object>> HandoffRows(Dictionary<string, object> state, string key)
    {
        object value;
        if (!state.TryGetValue(key, out value) || !(value is System.Collections.IList)) throw new InvalidDataException("交接状态列表无效：" + key);
        foreach (object item in (System.Collections.IList)value)
        {
            var row = item as Dictionary<string, object>;
            if (row == null) throw new InvalidDataException("交接状态列表项无效：" + key);
            yield return row;
        }
    }

    public void RestoreHandoff(Dictionary<string, object> state)
    {
        if (state == null || HandoffInteger(state, "version") != 1 || String.IsNullOrWhiteSpace(HandoffString(state, "requestId", false)))
            throw new InvalidDataException("交接状态格式无效。");
        restoredConversationId = HandoffInteger(state, "activeConversationId");
        if (restoredConversationId <= 0) throw new InvalidDataException("交接当前对话标识无效。");
        var restoredDrafts = new Dictionary<long, ConversationDraft>();
        var restoredAttachments = new Dictionary<long, List<PendingAttachment>>();
        foreach (Dictionary<string, object> item in HandoffRows(state, "drafts"))
        {
            long id = HandoffInteger(item, "conversationId");
            if (id <= 0 || restoredDrafts.ContainsKey(id)) throw new InvalidDataException("交接草稿的对话标识无效或重复。");
            string draftText = HandoffString(item, "text", false);
            if (draftText.Length > 8000) throw new InvalidDataException("交接草稿超过输入长度限制。");
            restoredDrafts.Add(id, new ConversationDraft { Text = draftText, RecipientId = HandoffString(item, "recipientId", true) });
        }
        foreach (Dictionary<string, object> item in HandoffRows(state, "attachments"))
        {
            long id = HandoffInteger(item, "conversationId");
            string attachmentPath = HandoffString(item, "path", false);
            object uploadedId;
            if (id <= 0 || String.IsNullOrWhiteSpace(attachmentPath) || !item.TryGetValue("id", out uploadedId) || uploadedId != null)
                throw new InvalidDataException("交接附件无效或包含未确认的上传。");
            if (!restoredDrafts.ContainsKey(id)) throw new InvalidDataException("交接附件缺少所属对话草稿。");
            List<PendingAttachment> list;
            if (!restoredAttachments.TryGetValue(id, out list)) restoredAttachments[id] = list = new List<PendingAttachment>();
            if (list.Count >= 10) throw new InvalidDataException("单个对话的交接附件超过上限。");
            list.Add(new PendingAttachment { Path = attachmentPath, Id = null });
        }
        string warning = HandoffString(state, "warning", true);
        foreach (var pair in restoredDrafts) drafts.Add(pair.Key, pair.Value);
        foreach (var pair in restoredAttachments) attachmentDrafts.Add(pair.Key, pair.Value);
        restoredWarning = warning;
    }

    public void ResumeAfterHandoff()
    {
        if (!handingOff || stopping) return;
        handingOff = false;
        Enabled = true;
        poll.Start();
    }

    public async Task<object> PrepareHandoffAsync(string requestId)
    {
        if (handingOff || stopping) throw new InvalidOperationException("交接已开始。");
        if (!HandoffReady || String.IsNullOrWhiteSpace(requestId)) throw new InvalidOperationException("交接状态尚未就绪。");
        handingOff = true;
        discussion = null;
        poll.Stop();
        Enabled = false;
        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(25);
            while (mutating || syncing || loadingHistory || activeRequests != 0 || Application.OpenForms.Count > 1)
            {
                if (stopping || DateTime.UtcNow >= deadline) throw new InvalidOperationException("等待当前操作结束超时，已取消交接。");
                await Task.Delay(100);
            }
            Recipient recipient = recipientBox.SelectedItem as Recipient;
            if (activeConversationId > 0) drafts[activeConversationId] = new ConversationDraft { Text = messageInput.Text, RecipientId = recipient == null ? null : recipient.Id };
            if (uncertainOperation || (errorLabel.Visible && errorLabel.Text.Contains("未确认成功")))
                throw new InvalidOperationException("存在结果未确认的操作，请先核对后再更新。");
            foreach (var pair in attachmentDrafts) foreach (PendingAttachment item in pair.Value)
                if (item.Id != null || item.UploadUncertain) throw new InvalidOperationException("存在上传或发送结果未确认的附件，请先核对并处理草稿后再更新。");
            foreach (var pair in attachmentDrafts)
                if (!drafts.ContainsKey(pair.Key)) throw new InvalidOperationException("附件草稿缺少收件人状态，已取消交接。");
            var savedDrafts = new List<object>();
            foreach (var pair in drafts) savedDrafts.Add(new { conversationId = pair.Key, text = pair.Value.Text, recipientId = pair.Value.RecipientId });
            var savedAttachments = new List<object>();
            foreach (var pair in attachmentDrafts) foreach (PendingAttachment item in pair.Value)
                savedAttachments.Add(new { conversationId = pair.Key, path = item.Path, id = item.Id });
            string warning = errorLabel.Visible ? errorLabel.Text : restoredWarning;
            return new { version = 1, requestId = requestId, activeConversationId = activeConversationId, drafts = savedDrafts, attachments = savedAttachments, warning = warning };
        }
        catch
        {
            ResumeAfterHandoff();
            throw;
        }
    }
    public void ReconnectHandoff(string baseUrl, string adminToken)
    {
        var replacement = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        replacement.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        replacement.Timeout = TimeSpan.FromSeconds(12);
        replacement.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        HttpClient previous = client;
        client = replacement;
        discussion = null;
        previous.Dispose();
        connected = false;
        SetStatus("正在重新连接，进度待刷新", true);
        ResumeAfterHandoff();
        if (!stopping) poll.Start();
    }


    public ChatForm(string baseUrl, string adminToken)
    {
        Text = "智能体本地聊天室";
        Name = "ChatForm";
        AccessibleName = Text;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Font = new Font("Microsoft YaHei UI", 9F);
        ForeColor = ink;
        BackColor = Color.White;
        MinimumSize = new Size(880, 600);
        Size = new Size(1360, 860);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch (ArgumentException) { }
        catch (System.IO.IOException) { }
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        client = new HttpClient(handler);
        client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(12);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        BuildWindow();
        WatchSystemPalette(this);
        UpdateSystemPalette(this);
        WireEvents();
        memberWheelFilter = new MemberWheelFilter(this);
        Application.AddMessageFilter(memberWheelFilter);
        UpdateButtons();
    }

    private static T Identify<T>(T control, string name, string accessible) where T : Control
    {
        control.Name = name;
        control.AccessibleName = accessible;
        return control;
    }

    private static bool HighContrast { get { return SystemInformation.HighContrast; } }

    private sealed class PaletteColors
    {
        public readonly Color Back, Fore;
        public PaletteColors(Control control) { Back = control.BackColor; Fore = control.ForeColor; }
    }

    private static readonly ConditionalWeakTable<Control, PaletteColors> normalPalette = new ConditionalWeakTable<Control, PaletteColors>();
    private bool paletteUpdatePending;

    private static void ApplySystemPalette(Control control)
    {
        normalPalette.GetValue(control, delegate(Control item) { return new PaletteColors(item); });
        foreach (Control child in control.Controls) ApplySystemPalette(child);
        bool input = control is TextBoxBase || control is ComboBox || control is ListView;
        control.BackColor = input ? SystemColors.Window : SystemColors.Control;
        control.ForeColor = input ? SystemColors.WindowText : SystemColors.ControlText;
        control.Invalidate();
    }

    private static void UpdateSystemPalette(Control control)
    {
        if (HighContrast) { ApplySystemPalette(control); return; }
        PaletteColors colors;
        bool changed = normalPalette.TryGetValue(control, out colors);
        if (changed)
        {
            control.BackColor = colors.Back;
            control.ForeColor = colors.Fore;
            normalPalette.Remove(control);
        }
        foreach (Control child in control.Controls) UpdateSystemPalette(child);
        if (changed) control.Invalidate();
    }

    private static void WatchSystemPalette(Control control)
    {
        control.ControlAdded += SystemPaletteControlAdded;
        foreach (Control child in control.Controls) WatchSystemPalette(child);
    }

    private static void SystemPaletteControlAdded(object sender, ControlEventArgs e)
    {
        WatchSystemPalette(e.Control);
        UpdateSystemPalette(e.Control);
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if ((message.Msg != 0x001A && message.Msg != 0x0015 && message.Msg != 0x031A) || recipientBox == null || paletteUpdatePending || IsDisposed || Disposing) return;
        // Coalesce the Windows settings/color/theme broadcasts after their caches update.
        paletteUpdatePending = true;
        BeginInvoke((MethodInvoker)delegate
        {
            paletteUpdatePending = false;
            if (!IsDisposed && !Disposing) { UpdateSystemPalette(this); QueueMessageLayout(); }
        });
    }


    private Button MakeButton(string name, string text, bool primary)
    {
        var button = Identify(new ModernButton(primary), name, text);
        button.Text = text;
        button.AutoSize = false;
        button.MinimumSize = new Size(82, 32);
        button.Padding = new Padding(8, 2, 8, 2);
        button.Margin = new Padding(0, 0, 8, 6);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = primary ? green : Color.FromArgb(218, 222, 225);
        button.BackColor = primary ? green : Color.White;
        button.ForeColor = primary ? Color.White : ink;
        button.Cursor = Cursors.Hand;
        return button;
    }

    private Button MakeToolbarButton(string name, string text, bool featured, int width)
    {
        var button = Identify(new ModernButton(false, false, false, !featured), name, text);
        button.Text = text;
        button.Size = new Size(width, 34);
        button.MinimumSize = Size.Empty;
        button.Margin = new Padding(0, 0, 8, 0);
        button.Cursor = Cursors.Hand;
        return button;
    }

    private ListView MakeList(string name, params string[] columns)
    {
        var list = Identify(new RoundedListView(), name, name == "ConversationList" ? "历史对话列表" : "操作记录列表");
        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.MultiSelect = false;
        list.HideSelection = false;
        list.BorderStyle = BorderStyle.None;
        list.BackColor = Color.White;
        list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        list.ShowItemToolTips = true;
        foreach (string column in columns) list.Columns.Add(column, 100);
        return list;
    }

    private Button MenuButton(string name, string title, ContextMenuStrip menu)
    {
        Button button = MakeToolbarButton(name, title, false, 68);
        button.Anchor = AnchorStyles.Right;
        button.Margin = Padding.Empty;
        button.Click += delegate { menu.Show(button, new Point(button.Width, button.Height), ToolStripDropDownDirection.BelowLeft); };
        button.Disposed += delegate { menu.Dispose(); };
        return button;
    }

    private void BuildWindow()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = Padding.Empty };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 310));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        Controls.Add(root);
        root.Controls.Add(BuildMembers(), 0, 0);
        var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var heading = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 0, 18, 0), ColumnCount = 6, RowCount = 1, Margin = Padding.Empty };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 1; i < heading.ColumnCount; i++) heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        groupTitle = Identify(new Label { Text = "本地协作群", Dock = DockStyle.Fill, Font = new Font(Font.FontFamily, 14F, FontStyle.Bold), ForeColor = ink, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, AutoEllipsis = true }, "GroupTitle", "本地协作群");
        groupSubtitle = new Label { Name = "GroupSubtitle", AutoSize = true, ForeColor = muted, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 14, 0) };
        connectionLabel = Identify(new Label { Text = "●  正在连接", AutoSize = true, ForeColor = muted, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 14, 0) }, "ConnectionIndicator", "正在连接本机服务");
        jumpLatest = MakeToolbarButton("LatestHistoryButton", "返回最新消息", true, 154);
        jumpLatest.Visible = false;
        jumpLatest.Anchor = AnchorStyles.Right;
        jumpLatest.Click += async delegate
        {
            if (browsingHistory) await ShowHistoryPageAsync(true);
            else { messageHistory.AutoScrollPosition = new Point(0, Int32.MaxValue); UpdateReadingStatus(); }
        };
        var searchButton = MakeToolbarButton("SearchButton", "搜索", false, 64);
        searchButton.Anchor = AnchorStyles.Right;
        searchButton.Click += delegate { ShowSearchDialog(); };
        var more = new ContextMenuStrip();
        more.Items.Add("群工具", null, async delegate { await ShowGroupToolsAsync(); }).Name = "GroupToolsButton";
        more.Items.Add("工作证明与积分排行", null, async delegate { await ShowScoringAsync(); }).Name = "ScoringButton";
        more.Items.Add(new ToolStripSeparator());
        more.Items.Add("操作记录", null, delegate { ShowAuditDialog(); }).Name = "AuditToggle";
        more.Items.Add("服务状态", null, async delegate { await ShowHealthDialogAsync(); }).Name = "HealthButton";
        more.Items.Add("保存 MCP 接入文档…", null, delegate { SaveConnectionDocument(); }).Name = "McpDocButton";
        heading.Controls.Add(groupTitle, 0, 0);
        heading.Controls.Add(groupSubtitle, 1, 0);
        heading.Controls.Add(connectionLabel, 2, 0);
        heading.Controls.Add(jumpLatest, 3, 0);
        heading.Controls.Add(searchButton, 4, 0);
        heading.Controls.Add(MenuButton("MoreButton", "更多", more), 5, 0);
        heading.Resize += delegate { UpdateConversationSummary(); };
        main.Controls.Add(heading, 0, 0);
        var workspace = Identify(new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty }, "WorkspaceTabs", "群聊");
        workspace.Controls.Add(BuildChat());
        main.Controls.Add(workspace, 0, 1);
        root.Controls.Add(main, 1, 0);
        errorLabel = Identify(new Label { AutoSize = true, Dock = DockStyle.Fill, ForeColor = Color.FromArgb(177, 50, 40), BackColor = Color.FromArgb(255, 243, 240), Padding = new Padding(12, 6, 12, 6), Visible = false }, "ErrorLabel", "操作错误");
        root.Controls.Add(errorLabel, 0, 1);
        root.SetColumnSpan(errorLabel, 2);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Color.FromArgb(249, 250, 251), Padding = new Padding(12, 0, 12, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        statusLabel = Identify(new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Text = "正在连接…", ForeColor = muted, AutoEllipsis = true }, "StatusLabel", "正在连接…");
        var safety = new Label { Text = "同一系统账户不隔离 · 管理员可见定向消息", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = muted, AutoEllipsis = true };
        safety.AccessibleName = safety.Text;
        footer.Controls.Add(statusLabel, 0, 0);
        footer.Controls.Add(safety, 1, 0);
        confirmUncertainButton = MakeButton("ConfirmUncertainButton", "核对未确认操作", false);
        confirmUncertainButton.Size = new Size(128, 28);
        confirmUncertainButton.MinimumSize = Size.Empty;
        confirmUncertainButton.Margin = Padding.Empty;
        confirmUncertainButton.Visible = false;
        confirmUncertainButton.Enabled = false;
        confirmUncertainButton.Click += delegate
        {
            if (!uncertainOperation || mutating || activeRequests != 0) return;
            int revision = uncertaintyRevision;
            if (MessageBox.Show(this, "请先核对所有未确认操作的实际结果，包括消息、附件和管理操作。确认后仅解除更新阻塞，不会重试、撤销或修改任何操作。\r\n\r\n确定已经完成核对？", "确认已核对", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (revision != uncertaintyRevision || mutating || activeRequests != 0) { MessageBox.Show(this, "核对期间又有操作发生，请重新核对。", "确认已核对", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            uncertainOperation = false;
            if (errorLabel.Visible && errorLabel.Text.Contains("未确认成功")) errorLabel.Visible = false;
            restoredWarning = null;
            confirmUncertainButton.Visible = confirmUncertainButton.Enabled = false;
            SetStatus("已人工确认未确认操作；不会自动重试。", false);
        };
        footer.Controls.Add(confirmUncertainButton, 2, 0);
        root.Controls.Add(footer, 0, 2);
        root.SetColumnSpan(footer, 2);
    }

    private Control BuildMembers()
    {
        var sidebar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 9, Padding = new Padding(16, 12, 14, 6), BackColor = Color.FromArgb(245, 248, 251), Margin = Padding.Empty };
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 80));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        var conversationActions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 1, Margin = new Padding(0, 0, 0, 4) };
        conversationActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        newConversationButton = MakeButton("NewConversationButton", "新建对话", true);
        newConversationButton.Dock = DockStyle.Fill;
        newConversationButton.MinimumSize = Size.Empty;
        newConversationButton.Margin = Padding.Empty;
        conversationActions.Controls.Add(newConversationButton, 0, 0);
        sidebar.Controls.Add(conversationActions, 0, 0);
        sidebar.Controls.Add(new Label { Text = "历史对话", Dock = DockStyle.Fill, ForeColor = muted, Font = new Font(Font.FontFamily, 8.5F), TextAlign = ContentAlignment.MiddleLeft }, 0, 1);
        conversationList = MakeList("ConversationList", "对话");
        conversationList.HeaderStyle = ColumnHeaderStyle.None;
        conversationList.BackColor = Color.FromArgb(250, 252, 254);
        conversationList.Columns[0].Width = 250;
        conversationList.Columns.Add("", Scaled(36));
        conversationList.SmallImageList = new ImageList { ImageSize = new Size(1, Scaled(38)), ColorDepth = ColorDepth.Depth32Bit };
        conversationList.OwnerDraw = true;
        conversationList.DrawColumnHeader += delegate(object sender, DrawListViewColumnHeaderEventArgs args) { };
        conversationList.DrawItem += delegate(object sender, DrawListViewItemEventArgs args) { args.DrawDefault = false; };
        conversationList.DrawSubItem += DrawConversationSubItem;
        conversationList.MouseDown += ConversationMouseDown;
        conversationList.MouseMove += ConversationMouseMove;
        conversationList.MouseLeave += delegate { if (hoverConversationIndex != -1) { hoverConversationIndex = -1; conversationList.Invalidate(); } conversationList.Cursor = Cursors.Default; };
        conversationList.MouseUp += ConversationMouseUp;
        conversationList.KeyDown += ConversationKeyDown;
        conversationList.ClientSizeChanged += delegate {
            conversationList.Columns[0].Width = Math.Max(80, conversationList.ClientSize.Width - conversationList.Columns[1].Width - 1);
        };
        sidebar.Controls.Add(conversationList, 0, 2);
        memberHeading = Identify(new Label { Text = "群成员", Font = new Font(Font.FontFamily, 10.5F, FontStyle.Bold), ForeColor = ink, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, "MemberHeading", "群成员");
        var memberHeader = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var batch = new ContextMenuStrip();
        bulkApproveButton = new ToolStripMenuItem("全部批准（立即生效）") { Name = "BulkApproveButton" };
        bulkRevokeButton = new ToolStripMenuItem("全部撤销…") { Name = "BulkRevokeButton" };
        batch.Items.Add(bulkApproveButton);
        batch.Items.Add(bulkRevokeButton);
        var manage = MenuButton("BulkMenuButton", "批量管理", batch);
        manage.Width = 84;
        manage.Dock = DockStyle.Right;
        memberHeader.Controls.Add(memberHeading);
        memberHeader.Controls.Add(manage);
        sidebar.Controls.Add(memberHeader, 0, 3);
        registrationButton = MakeButton("RegistrationButton", "开启新成员登记", false);
        registrationButton.Dock = DockStyle.Fill;
        registrationButton.Margin = new Padding(0, 2, 0, 4);
        sidebar.Controls.Add(registrationButton, 0, 4);
        memberSummary = new Label { Text = "正在读取成员…", Dock = DockStyle.Fill, ForeColor = muted, Font = new Font(Font.FontFamily, 8.5F), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        sidebar.Controls.Add(memberSummary, 0, 5);
        var filterFrame = new InputFrame { Dock = DockStyle.Fill, Padding = new Padding(11, 0, 11, 0), Margin = new Padding(0, 2, 0, 8), BackColor = Color.White };
        memberFilter = Identify(new HintBox("按名称、模型或状态筛选") { BorderStyle = BorderStyle.None, BackColor = filterFrame.BackColor, ForeColor = ink, Margin = Padding.Empty }, "MemberFilter", "筛选成员名、模型或状态");
        memberFilter.TextChanged += delegate { ApplyMemberFilter(); };
        filterFrame.Controls.Add(memberFilter);
        filterFrame.Layout += delegate {
            Rectangle area = filterFrame.DisplayRectangle;
            memberFilter.SetBounds(area.Left, Math.Max(0, (area.Height - memberFilter.Height) / 2), Math.Max(1, area.Width), memberFilter.Height);
        };
        sidebar.Controls.Add(filterFrame, 0, 6);
        var memberHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(245, 248, 251), Margin = new Padding(0, 2, 0, 8) };
        memberList = Identify(new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = false, BackColor = Color.FromArgb(245, 248, 251), Margin = Padding.Empty }, "AgentList", "群成员列表");
        memberList.AccessibleRole = AccessibleRole.Pane;
        memberList.Resize += delegate { LayoutMemberRows(); };
        memberScroll = new SlimScrollBar { Name = "MemberScrollBar", AccessibleName = "群成员列表滚动条" };
        memberScroll.Visible = false;
        memberScroll.ValueChanged += delegate { SetMemberScrollOffset(memberScroll.Value); };
        memberEmpty = new Label { Dock = DockStyle.Fill, Text = "暂无成员\r\n开启登记后，等待智能体申请", TextAlign = ContentAlignment.MiddleCenter, ForeColor = muted, BackColor = Color.FromArgb(245, 248, 251), AutoEllipsis = true, Visible = false };
        memberHost.Controls.Add(memberList);
        memberHost.Controls.Add(memberScroll);
        memberHost.Controls.Add(memberEmpty);
        memberEmpty.BringToFront();
        memberHost.Resize += delegate { LayoutMemberScrollbar(); };
        sidebar.Controls.Add(memberHost, 0, 7);
        sidebar.Controls.Add(new Label { Text = "双击成员插入 @提及 · 禁言后仍可阅读", Dock = DockStyle.Fill, ForeColor = muted, Font = new Font(Font.FontFamily, 8.5F), AutoEllipsis = true }, 0, 8);
        memberToolTip = new ToolTip();
        memberToolTip.SetToolTip(memberList, "双击成员可插入 @提及");
        return sidebar;
    }

    private string conversationSummary;
    private void UpdateConversationSummary()
    {
        string text = groupSubtitle.Parent.Width < Scaled(820) ? "#" + activeConversationId : conversationSummary;
        if (activeConversationId > 0 && groupSubtitle.Text != text) groupSubtitle.Text = text;
    }

    private Control BuildProgress()
    {
        var board = Identify(new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 2, Margin = Padding.Empty,
            Padding = new Padding(12, 3, 12, 4), BackColor = Color.FromArgb(232, 246, 243) }, "TaskProgress", "当前对话任务进度");
        board.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 122));
        board.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        board.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86));
        board.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        board.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        board.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        progressCount = Identify(new Label { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font(Font, FontStyle.Bold), ForeColor = Color.FromArgb(4, 99, 88), Margin = Padding.Empty }, "ProgressCount", "完成任务数");
        progressTrack = new BufferedPanel { Dock = DockStyle.Fill, Margin = new Padding(2, 6, 16, 9), Name = "ProgressTrack" };
        progressTrack.Paint += delegate(object sender, PaintEventArgs e)
        {
            e.Graphics.Clear(HighContrast ? SystemColors.Window : Color.FromArgb(189, 222, 216));
            if (progressDone > 0 && progressTotal > 0)
                using (var brush = new SolidBrush(HighContrast ? SystemColors.Highlight : green))
                    e.Graphics.FillRectangle(brush, 0, 0, Math.Max(1, (int)Math.Round(progressTrack.Width * (double)progressDone / progressTotal)), progressTrack.Height);
        };
        progressTitle = new Label { Name = "ProgressTitle", Dock = DockStyle.Fill, Font = new Font(Font.FontFamily, 10F, FontStyle.Bold),
            UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        progressSummary = new Label { Name = "ProgressSummary", Dock = DockStyle.Fill, UseMnemonic = false,
            AutoEllipsis = true, ForeColor = Color.FromArgb(58, 88, 94), TextAlign = ContentAlignment.MiddleLeft };
        progressReport = new Label { Name = "ProgressReport", Dock = DockStyle.Fill, Margin = Padding.Empty,
            ForeColor = Color.FromArgb(58, 88, 94), TextAlign = ContentAlignment.MiddleRight };
        progressSummary.Resize += delegate { UpdateProgressSummary(); };
        resultsButton = MakeButton("ResultsButton", "查看成果", true);
        resultsButton.MinimumSize = Size.Empty;
        resultsButton.Margin = new Padding(6, 0, 0, 0);
        resultsButton.Dock = DockStyle.Fill;
        resultsButton.Click += delegate { ShowResults(); };
        tasksButton = MakeToolbarButton("TasksButton", "任务详情", true, 86);
        tasksButton.Margin = Padding.Empty;
        tasksButton.Anchor = AnchorStyles.Right;
        tasksButton.Click += delegate { ShowTasksDialog(); };
        board.Controls.Add(progressCount, 0, 0);
        board.Controls.Add(progressTrack, 0, 1);
        board.Controls.Add(progressTitle, 1, 0);
        board.Controls.Add(progressSummary, 1, 1);
        board.Controls.Add(tasksButton, 2, 0);
        board.Controls.Add(progressReport, 2, 1);
        board.SetColumnSpan(progressReport, 2);
        board.Controls.Add(resultsButton, 3, 0);
        ClearTaskState();
        return board;
    }

    private Control BuildChat()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, ColumnCount = 1, Margin = Padding.Empty };
        chatLayout = layout;
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 98));
        layout.Controls.Add(BuildProgress(), 0, 0);
        var historyHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Color.FromArgb(240, 244, 248) };
        messageHistory = Identify(new HistoryPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(240, 244, 248), AutoScroll = true, Margin = Padding.Empty }, "MessageHistory", "尚无消息，发送第一条消息开始协作。");
        messageHistory.Resize += delegate { QueueMessageLayout(); };
        messageHistory.Scroll += delegate { if (!layingOutMessages) UpdateReadingStatus(); };
        messageHistory.MouseWheel += delegate { if (!layingOutMessages) UpdateReadingStatus(); };
        loadingOverlay = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(240, 244, 248), Visible = false };
        loadingLabel = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = muted, Font = new Font(Font.FontFamily, 11F, FontStyle.Bold), Text = "正在加载对话…" };
        loadingOverlay.Controls.Add(loadingLabel);
        historyHost.Controls.Add(messageHistory);
        historyHost.Controls.Add(loadingOverlay);
        loadingOverlay.BringToFront();
        pinnedBar = new Panel { Dock = DockStyle.Fill, Height = 32, Visible = false, BackColor = Color.FromArgb(255, 247, 237), Margin = new Padding(24, 6, 24, 0) };
        var pinLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
        pinLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pinLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        pinnedLabel = Identify(new Label { Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = Color.FromArgb(146, 64, 14), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 0, 0), Cursor = Cursors.Hand }, "PinnedMessageLabel", "置顶消息");
        pinnedLabel.Click += async delegate { if (pinnedMessageId > 0 && activeConversationId > 0) await JumpToMessageAsync(activeConversationId, pinnedMessageId); };
        pinnedUnpinButton = MakeToolbarButton("UnpinMessageButton", "取消置顶", false, 88);
        pinnedUnpinButton.Dock = DockStyle.Fill;
        pinnedUnpinButton.Margin = Padding.Empty;
        pinnedUnpinButton.Click += async delegate { if (pinnedMessageId > 0) await SetPinnedAsync(pinnedMessageId, false); };
        pinLayout.Controls.Add(pinnedLabel, 0, 0);
        pinLayout.Controls.Add(pinnedUnpinButton, 1, 0);
        pinnedBar.Controls.Add(pinLayout);
        layout.Controls.Add(pinnedBar, 0, 1);
        layout.Controls.Add(historyHost, 0, 2);
        var compose = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(12, 4, 12, 6), BackColor = Color.White, Margin = Padding.Empty };
        compose.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        compose.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 98));
        compose.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        compose.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        compose.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var targetRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = new Padding(0, 0, 0, 4) };
        targetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        targetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        targetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        targetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        targetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        targetRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        recipientBox = Identify(new RecipientComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.None, Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(246, 248, 251), ForeColor = ink, DropDownWidth = 480, DrawMode = DrawMode.OwnerDrawFixed }, "RecipientBox", "消息接收者");
        recipientBox.ItemHeight = Math.Max(18, recipientBox.Font.Height + 4);
        recipientBox.DrawItem += DrawRecipientItem;
        recipientBox.Items.Add(new Recipient(null, "广播 · 所有已批准成员", true));
        recipientBox.SelectedIndex = 0;
        var recipientFrame = new InputFrame { Dock = DockStyle.Fill, Padding = new Padding(4, 3, 4, 3), BackColor = recipientBox.BackColor, Margin = Padding.Empty };
        recipientFrame.Controls.Add(recipientBox);
        recipientFrame.Layout += delegate
        {
            Rectangle area = recipientFrame.DisplayRectangle;
            recipientBox.SetBounds(area.Left, area.Top, Math.Max(1, area.Width), recipientBox.PreferredHeight);
        };
        targetRow.Controls.Add(recipientFrame, 0, 0);
        compose.Controls.Add(targetRow, 0, 0);
        compose.SetColumnSpan(targetRow, 2);
        commandButton = MakeToolbarButton("CollaborationCommands", "发送方式", false, 88);
        commandButton.Margin = new Padding(8, 0, 0, 0);
        var commands = new ContextMenuStrip();
        var chatOnly = commands.Items.Add("只发聊天（本条）", null, async delegate { await SendMessageAsync(""); });
        var asTask = commands.Items.Add("作为任务发送", null, async delegate { await SendMessageAsync("/任务 "); });
        var asWeb = commands.Items.Add("作为离线网页任务发送并实测", null, async delegate { await SendMessageAsync("/任务 【网页实测】"); });
        commands.Opening += delegate {
            bool available = sendButton.Enabled && CanDispatch() && !messageInput.Text.TrimStart().StartsWith("/");
            chatOnly.Enabled = asTask.Enabled = asWeb.Enabled = available;
        };
        commands.Items.Add(new ToolStripSeparator());
        AddCommand(commands, "/协作 ", "目标　开始协作，每 3 分钟汇报");
        AddCommand(commands, "/协作 #", "任务编号　使用已有管理员任务（如 /协作 #1）");
        AddCommand(commands, "/停止协作", "　只停止当前任务");
        commands.Items.Add(new ToolStripSeparator());
        AddCommand(commands, "/开启自主", "　授权自动执行本对话此后新建的管理员任务");
        AddCommand(commands, "/任务 ", "目标　自主开启时提交目标排队");
        AddCommand(commands, "/关闭自主", "　停止接单，释放当前自动任务并取消排队，保留手动协作");
        commands.Items.Add(new ToolStripSeparator());
        AddCommand(commands, "/进度", "　立即按成员汇报");
        AddCommand(commands, "/汇报", "　每 3 分钟按成员汇报");
        AddCommand(commands, "/停止汇报", "　关闭定时汇报");
        commandButton.ContextMenuStrip = commands;
        commandButton.Click += delegate { commands.Show(commandButton, new Point(0, 0), ToolStripDropDownDirection.AboveRight); };
        commandButton.Disposed += delegate { commands.Dispose(); };
        targetRow.Controls.Add(commandButton, 1, 0);
        var inputFrame = new InputFrame { Dock = DockStyle.Fill, Padding = new Padding(10, 5, 10, 5), Margin = new Padding(0, 0, 8, 0), BackColor = Color.FromArgb(250, 252, 254) };
        messageInput = Identify(new HintBox("输入消息，@ 提及成员") { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.None, MaxLength = 8000, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = inputFrame.BackColor, ForeColor = ink, Font = new Font(Font.FontFamily, 9.5F), Margin = Padding.Empty }, "MessageInput", "消息内容");
        inputFrame.Controls.Add(messageInput);
        replyBar = new Panel { Dock = DockStyle.Fill, Height = 28, Visible = false, BackColor = Color.FromArgb(255, 247, 237), Margin = new Padding(0, 0, 0, 4) };
        var replyLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
        replyLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        replyLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        replyLabel = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = Color.FromArgb(146, 64, 14), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 0, 0) };
        replyCancelButton = MakeToolbarButton("CancelReplyButton", "取消", false, 60);
        replyCancelButton.Dock = DockStyle.Fill;
        replyCancelButton.Margin = Padding.Empty;
        replyCancelButton.Click += delegate { ClearReplyTarget(); };
        replyLayout.Controls.Add(replyLabel, 0, 0);
        replyLayout.Controls.Add(replyCancelButton, 1, 0);
        replyBar.Controls.Add(replyLayout);
        compose.Controls.Add(replyBar, 0, 1);
        compose.SetColumnSpan(replyBar, 2);
        compose.Controls.Add(inputFrame, 0, 2);
        attachmentLabel = new ShortcutLabel { Name = "AttachmentSummary", AutoSize = false, ForeColor = muted, TextAlign = ContentAlignment.MiddleRight, Margin = Padding.Empty, AutoEllipsis = true, UseMnemonic = false };
        attachmentToolTip = new ToolTip();
        attachmentLabel.Resize += delegate { UpdateComposeHint(); };
        attachmentLabel.Click += delegate { ShowAttachmentNames(); };
        var attachmentMenu = new ContextMenuStrip();
        attachmentMenu.Items.Add("清除已选附件", null, delegate { ClearAttachments(); });
        attachmentLabel.ContextMenuStrip = attachmentMenu;
        attachmentLabel.AccessibleDescription = "右键可清除尚未上传的附件草稿";
        var summaryHost = new Panel { Dock = DockStyle.Fill, Margin = new Padding(12, 0, 14, 0) };
        summaryHost.Layout += delegate { attachmentLabel.Bounds = summaryHost.ClientRectangle; };
        attachmentLabel.Font = new Font(Font.FontFamily, 8.5F);
        summaryHost.Controls.Add(attachmentLabel);
        targetRow.Controls.Add(summaryHost, 2, 0);
        clearAttachmentButton = MakeToolbarButton("ClearAttachmentButton", "清除", false, 58);
        clearAttachmentButton.Click += delegate { ClearAttachments(); };
        targetRow.Controls.Add(clearAttachmentButton, 3, 0);
        attachmentButton = MakeToolbarButton("AttachmentButton", "附件", false, 90);
        attachmentButton.Dock = DockStyle.Fill;
        attachmentButton.Margin = Padding.Empty;
        targetRow.Controls.Add(attachmentButton, 4, 0);
        sendButton = MakeButton("SendButton", "发送", true);
        sendButton.MinimumSize = Size.Empty;
        sendButton.Dock = DockStyle.Fill;
        sendButton.Margin = Padding.Empty;
        compose.Controls.Add(sendButton, 1, 2);
        layout.Controls.Add(compose, 0, 3);
        return layout;
    }


    private Control BuildAudit()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var tools = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        tools.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        auditFilter = Identify(new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 0, 8, 4), MaxLength = 200 }, "AuditFilter", "筛选操作者、操作或对象");
        auditFilter.TextChanged += delegate { ApplyAuditFilter(); };
        auditFilter.HandleCreated += delegate { SendMessage(auditFilter.Handle, 0x1501, (IntPtr)1, "筛选操作者 / 操作 / 对象"); };
        auditExportButton = MakeToolbarButton("AuditExportButton", "导出 CSV", false, 96);
        auditExportButton.Dock = DockStyle.Fill;
        auditExportButton.Margin = new Padding(0, 0, 0, 4);
        auditExportButton.Click += delegate { ExportAuditCsv(); };
        tools.Controls.Add(auditFilter, 0, 0);
        tools.Controls.Add(auditExportButton, 1, 0);
        auditEmpty = new Label { Text = "正在读取操作记录…", Dock = DockStyle.Fill, ForeColor = muted };
        auditList = MakeList("AuditList", "时间", "操作者", "操作", "对象");
        auditList.Columns[0].Width = 160;
        auditList.Columns[1].Width = 150;
        auditList.Columns[2].Width = 155;
        auditList.Columns[3].Width = 260;
        panel.Controls.Add(tools, 0, 0);
        panel.Controls.Add(auditEmpty, 0, 1);
        panel.Controls.Add(auditList, 0, 2);
        return panel;
    }

    private List<string[]> FilteredAuditRows()
    {
        string filter = auditFilter == null ? "" : auditFilter.Text.Trim();
        if (filter.Length == 0) return auditRowsAll;
        var result = new List<string[]>();
        foreach (string[] row in auditRowsAll)
        {
            bool matches = false;
            foreach (string value in row) if (value != null && value.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0) { matches = true; break; }
            if (matches) result.Add(row);
        }
        return result;
    }

    private void ApplyAuditFilter()
    {
        if (auditList == null || auditList.IsDisposed) return;
        var rows = FilteredAuditRows();
        ReconcileList(auditList, rows);
        bool filtering = auditFilter != null && auditFilter.Text.Trim().Length > 0;
        auditEmpty.Text = rows.Count == 0 ? (filtering ? "没有匹配的操作记录。" : "暂无操作记录。") : "显示 " + rows.Count + " 条操作记录（服务最多提供最近 200 条）";
    }

    private void ExportAuditCsv()
    {
        var rows = FilteredAuditRows();
        if (rows.Count == 0) return;
        using (var dialog = new SaveFileDialog())
        {
            dialog.Title = "导出操作记录 CSV";
            dialog.Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*";
            dialog.DefaultExt = "csv";
            dialog.AddExtension = true;
            dialog.OverwritePrompt = true;
            dialog.FileName = "操作记录-" + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".csv";
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                int count = WriteAuditCsv(dialog.FileName);
                SetStatus("已导出 " + count.ToString(CultureInfo.InvariantCulture) + " 条操作记录。", false);
            }
            catch (Exception ex)
            {
                if (!stopping) SetStatus("导出操作记录失败 · " + FriendlyError(ex), true);
            }
        }
    }

    private int WriteAuditCsv(string path)
    {
        var rows = FilteredAuditRows();
        var csv = new StringBuilder();
        csv.AppendLine("编号,时间,操作者,操作,对象");
        foreach (string[] row in rows)
        {
            for (int index = 0; index < row.Length; index++)
            {
                if (index > 0) csv.Append(',');
                string value = (row[index] ?? "").Replace("\"", "\"\"");
                if (value.Length > 0 && "=+-@\t\r".IndexOf(value[0]) >= 0) value = "'" + value;
                csv.Append('"').Append(value).Append('"');
            }
            csv.AppendLine();
        }
        System.IO.File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
        return rows.Count;
    }

    private void ShowAuditDialog()
    {
        if (auditDialog != null && !auditDialog.IsDisposed) { auditDialog.Activate(); return; }
        auditDialog = new Form { Name = "AuditDialog", Text = "操作记录", StartPosition = FormStartPosition.CenterParent, Size = new Size(840, 520), MinimumSize = new Size(640, 360), Font = Font, BackColor = Color.White, Padding = new Padding(18), ShowInTaskbar = false };
        auditDialog.Controls.Add(BuildAudit());
        auditList.Columns[0].Width = 165; auditList.Columns[1].Width = 140; auditList.Columns[2].Width = 150;
        auditList.Resize += delegate { if (auditList != null && !auditList.IsDisposed) auditList.Columns[3].Width = Math.Max(160, auditList.ClientSize.Width - 465); };
        auditDialog.FormClosed += delegate { auditList = null; auditEmpty = null; auditDialog = null; auditFilter = null; auditExportButton = null; auditRowsAll.Clear(); };
        WatchSystemPalette(auditDialog); UpdateSystemPalette(auditDialog);
        auditDialog.Show(this);
        if (!stopping) { var refresh = RefreshAsync(); }
    }

    private static string SafeFileName(string value)
    {
        string name = String.IsNullOrWhiteSpace(value) ? "对话" : value.Trim();
        foreach (char invalid in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        return name.Length > 60 ? name.Substring(0, 60) : name;
    }

    private async Task ExportConversationAsync(long conversationId, string title)
    {
        if (conversationId <= 0 || stopping) return;
        using (var dialog = new SaveFileDialog())
        {
            dialog.Title = "导出对话为 Markdown";
            dialog.Filter = "Markdown 文档 (*.md)|*.md|所有文件 (*.*)|*.*";
            dialog.DefaultExt = "md";
            dialog.AddExtension = true;
            dialog.OverwritePrompt = true;
            dialog.FileName = SafeFileName(title) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".md";
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                SetStatus("正在导出对话…", false);
                int count = await WriteConversationMarkdownAsync(conversationId, title, dialog.FileName);
                SetStatus("已导出 " + count.ToString(CultureInfo.InvariantCulture) + " 条消息。", false);
            }
            catch (Exception ex)
            {
                if (!stopping) SetStatus("导出失败 · " + FriendlyError(ex), true);
            }
        }
    }

    private async Task<int> WriteConversationMarkdownAsync(long conversationId, string title, string path)
    {
        var markdown = new StringBuilder();
        markdown.AppendLine("# " + (String.IsNullOrWhiteSpace(title) ? "对话 " + conversationId.ToString(CultureInfo.InvariantCulture) : title.Trim()));
        markdown.AppendLine();
        markdown.AppendLine("- 对话 ID：" + conversationId.ToString(CultureInfo.InvariantCulture));
        markdown.AppendLine("- 导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
        markdown.AppendLine();
        long after = 0;
        int total = 0;
        bool truncated = false;
        while (true)
        {
            Dictionary<string, object> page = await RequestAsync("api/messages?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture) + "&after=" + after.ToString(CultureInfo.InvariantCulture) + "&limit=200", null);
            if (Number(page, "conversationId") != conversationId) throw new ChatClientException("导出期间对话已变化。");
            var rows = new List<Dictionary<string, object>>(Rows(page, "messages"));
            if (rows.Count == 0) break;
            foreach (Dictionary<string, object> row in rows)
            {
                long messageId = Number(row, "id");
                string sender = DisplayName(Value(row, "from"));
                string to = Value(row, "to");
                bool directed = row.ContainsKey("to") && !String.IsNullOrEmpty(to);
                markdown.Append("### #").Append(messageId.ToString(CultureInfo.InvariantCulture)).Append(" · ").Append(DateText(Value(row, "createdAt"))).Append(" · ").Append(sender);
                markdown.AppendLine(directed ? " → " + DisplayName(to) + "（定向，管理员可见）" : " · 广播");
                long replyTo = Number(row, "replyTo");
                if (replyTo > 0) markdown.AppendLine("回复 #" + replyTo.ToString(CultureInfo.InvariantCulture));
                string text = Value(row, "text");
                if (!String.IsNullOrWhiteSpace(text)) { markdown.AppendLine(); markdown.AppendLine(text.TrimEnd()); }
                foreach (Dictionary<string, object> attachment in Rows(row, "attachments"))
                {
                    markdown.AppendLine();
                    markdown.AppendLine("- 附件：" + Value(attachment, "name") + "（" + Value(attachment, "size") + " B）");
                }
                markdown.AppendLine();
                total++;
                if (total >= 20000) { truncated = true; break; }
            }
            long next = Number(page, "cursor");
            if (next <= after || rows.Count < 200) break;
            after = next;
            if (truncated) break;
        }
        if (truncated) markdown.AppendLine("> 导出达到 20000 条上限，后续消息未包含。");
        System.IO.File.WriteAllText(path, markdown.ToString(), new UTF8Encoding(false));
        return total;
    }

    private async Task RenameConversationAsync(long conversationId, string title)
    {
        if (conversationId <= 0 || String.IsNullOrWhiteSpace(title) || mutating || stopping || !connected) return;
        await MutateAsync("api/admin/conversations/" + conversationId.ToString(CultureInfo.InvariantCulture) + "/rename", new { title = title.Trim() }, "对话已重命名。", null);
    }

    private string PromptForText(string caption, string label, string initial, int maxLength)
    {
        using (var dialog = new Form
        {
            Text = caption,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            Font = Font,
            ClientSize = new Size(420, 124),
            Padding = new Padding(16),
        })
        {
            var captionLabel = new Label { Text = label, Dock = DockStyle.Fill, ForeColor = ink, TextAlign = ContentAlignment.MiddleLeft };
            var input = new TextBox { Text = initial, MaxLength = Math.Max(1, maxLength), Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6) };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
            var save = new Button { Text = "保存", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(76, 30) };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(76, 30) };
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            layout.Controls.Add(captionLabel, 0, 0);
            layout.Controls.Add(input, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
            dialog.Controls.Add(layout);
            dialog.AcceptButton = save;
            dialog.CancelButton = cancel;
            input.SelectAll();
            input.Focus();
            return dialog.ShowDialog(this) == DialogResult.OK ? input.Text.Trim() : null;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        foreach (string unit in units)
        {
            value /= 1024d;
            if (value < 1024d || unit == "TB") return value.ToString("0.0", CultureInfo.InvariantCulture) + " " + unit;
        }
        return bytes.ToString(CultureInfo.InvariantCulture) + " B";
    }

    private static string FormatDuration(long seconds)
    {
        long hours = seconds / 3600, minutes = (seconds % 3600) / 60, rest = seconds % 60;
        if (hours > 0) return hours.ToString(CultureInfo.InvariantCulture) + " 小时 " + minutes.ToString(CultureInfo.InvariantCulture) + " 分";
        if (minutes > 0) return minutes.ToString(CultureInfo.InvariantCulture) + " 分 " + rest.ToString(CultureInfo.InvariantCulture) + " 秒";
        return rest.ToString(CultureInfo.InvariantCulture) + " 秒";
    }

    private async Task<Dictionary<string, object>> FetchHealthAsync()
    {
        return await RequestAsync("api/admin/health", null);
    }

    private static string FormatHealth(Dictionary<string, object> health)
    {
        Dictionary<string, object> counts = health.ContainsKey("counts") ? health["counts"] as Dictionary<string, object> : null;
        Dictionary<string, object> memory = health.ContainsKey("memory") ? health["memory"] as Dictionary<string, object> : null;
        var lines = new List<string>();
        lines.Add("版本：" + Value(health, "version") + "　Node：" + Value(health, "node"));
        lines.Add("端口：" + Value(health, "port") + "　运行：" + FormatDuration(Number(health, "uptimeSeconds")));
        lines.Add("数据库：" + FormatBytes(Number(health, "databaseBytes")) + "　WAL：" + FormatBytes(Number(health, "walBytes")));
        lines.Add("消息 revision：" + Value(health, "messageRevision"));
        if (counts != null) lines.Add("成员：" + Value(counts, "agents") + "　消息：" + Value(counts, "messages") + "　任务：" + Value(counts, "tasks") + "　对话：" + Value(counts, "conversations") + "　附件：" + Value(counts, "attachments"));
        if (memory != null) lines.Add("内存 RSS：" + FormatBytes(Number(memory, "rss")) + "　Heap：" + FormatBytes(Number(memory, "heapUsed")));
        return String.Join(Environment.NewLine, lines.ToArray());
    }

    private async Task ShowHealthDialogAsync()
    {
        if (stopping) return;
        var dialog = new Form { Name = "HealthDialog", Text = "服务状态", StartPosition = FormStartPosition.CenterParent, Size = new Size(560, 320), MinimumSize = new Size(460, 260), Font = Font, BackColor = Color.White, Padding = new Padding(16), ShowInTaskbar = false };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        var output = Identify(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(250, 252, 254), Font = new Font(Font.FontFamily, 9.5F) }, "HealthOutput", "服务状态");
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
        var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(76, 30) };
        var refresh = new Button { Text = "刷新", AutoSize = true, MinimumSize = new Size(76, 30) };
        close.Click += delegate { dialog.Close(); };
        buttons.Controls.Add(close);
        buttons.Controls.Add(refresh);
        layout.Controls.Add(output, 0, 0);
        layout.Controls.Add(buttons, 0, 1);
        dialog.Controls.Add(layout);
        dialog.CancelButton = close;
        Func<System.Threading.Tasks.Task> load = async delegate
        {
            try
            {
                string text = FormatHealth(await FetchHealthAsync());
                if (!output.IsDisposed) output.Text = text;
            }
            catch (Exception ex)
            {
                if (!output.IsDisposed) output.Text = "读取失败：" + FriendlyError(ex);
            }
        };
        refresh.Click += async delegate { await load(); };
        WatchSystemPalette(dialog);
        UpdateSystemPalette(dialog);
        dialog.FormClosed += delegate { dialog.Dispose(); };
        dialog.Show(this);
        await load();
    }

    private static string TaskStatusText(string status)
    {
        switch (status)
        {
            case "open": return "待认领";
            case "claimed": return "已认领";
            case "done": return "已完成";
            default: return status;
        }
    }

    private static string TaskPhase(Dictionary<string, object> task)
    {
        string phase = Value(task, "phase");
        switch (phase)
        {
            case "blocked": return "阻塞";
            case "stopped": return "已停止";
            case "plan": return "分工中";
            case "draft": return "制作中";
            case "merge": return "整合中";
            case "review": return "复核中";
            default: return TaskStatusText(Value(task, "status"));
        }
    }

    private void ClearTaskState()
    {
        discussion = null;
        newestTaskId = 0;
        taskSnapshotReady = managedTask = autoDispatch = hasResults = resultsButton.Enabled = false;
        focusTask = null;
        taskRowsById.Clear();
        progressTrack.Visible = false;
        progressCount.Text = progressCount.AccessibleName = "任务进度";
        progressTitle.Text = "正在同步任务…";
        fullSummary = compactSummary = queueSummary = progressSummary.Text = progressReport.Text = "";
        tasksButton.Enabled = false;
        if (taskDialog == null) return;
        taskDialogConversationId = 0;
        taskDialogTitle.Text = "正在切换对话…";
        taskList.Items.Clear();
        taskTitleInput.Clear();
        taskDescriptionInput.Clear();
        taskNoteInput.Clear();
        UpdateTaskSelection();
    }

    private void UpdateProgressSummary()
    {
        progressSummary.Text = progressSummary.Width < Scaled(480) ? compactSummary : fullSummary;
    }

    // A single admin snapshot drives both views. A room switch clears the previous
    // selection immediately; normal polling never navigates the user's task list.
    private void RenderTaskState(Dictionary<string, object> state)
    {
        object raw;
        var progress = state.TryGetValue("progress", out raw) ? raw as Dictionary<string, object> : null;
        focusTask = progress != null && progress.TryGetValue("focus", out raw) ? raw as Dictionary<string, object> : null;
        string currentPhase = focusTask == null ? "" : Value(focusTask, "phase");
        managedTask = currentPhase == "plan" || currentPhase == "draft" || currentPhase == "merge" || currentPhase == "review";
        taskRowsById.Clear();
        long done = 0, total = 0, latestTask = 0;
        foreach (var task in Rows(state, "tasks"))
        {
            if (Number(task, "conversationId") != activeConversationId) continue;
            taskRowsById[Number(task, "id")] = task;
            latestTask = Math.Max(latestTask, Number(task, "id"));
            total++;
            if (Value(task, "status") == "done") done++;
        }
        taskSnapshotReady = state.ContainsKey("tasks");
        if (progress != null)
        {
            total = Number(progress, "total");
            done = Number(progress, "done");
        }
        hasResults = done > 0;
        Dictionary<string,object> breakdown = focusTask;
        if (!managedTask && focusTask != null) taskRowsById.TryGetValue(Number(focusTask,"id"), out breakdown);
        long milestones = 0, reached = 0;
        if (breakdown != null) foreach (var item in Rows(breakdown, "items"))
        {
            milestones++;
            string step = Value(item, "state");
            if (step == "已交稿" || step == "上轮通过" || step == "已验收" || step == "已整合" || step == "已交付") reached++;
        }
        if (milestones > 0) { total = milestones; done = reached; }
        if (total != progressTotal || done != progressDone)
        {
            progressTotal = total;
            progressDone = done;
            progressTrack.Invalidate();
        }
        bool waiting = progress != null && progress.TryGetValue("waitingForTeam", out raw) && true.Equals(raw);
        // The queue count is room-wide. A manually opened task may also be in focus.
        bool queuedFocus = waiting && currentPhase == "open" && Number(progress, "queued") == Number(progress, "open");
        progressTrack.Visible = total > 0 && currentPhase != "plan" && !queuedFocus;
        progressCount.Text = progressCount.AccessibleName = currentPhase == "plan" ? "拆分目标中" : queuedFocus ? "等待成员" : total == 0 ? "任务进度" :
            (milestones > 0 ? (currentPhase == "done" ? "已验收  " : "子项进度  ") : "总任务  ") + done + " / " + total;
        string report = "";
        if (progress != null)
        {
            DateTimeOffset next;
            report = progress.TryGetValue("reportPaused", out raw) && true.Equals(raw) ? "汇报已暂停" :
                DateTimeOffset.TryParse(Value(progress, "nextReportAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out next)
                ? "下次汇报 " + next.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "未开启定时汇报";
        }
        progressReport.Text = report;
        bool autonomous = progress != null && progress.TryGetValue("autonomous", out raw) && true.Equals(raw);
        autoDispatch = autonomous;
        if (!autonomous || !taskSnapshotReady || newestTaskId != latestTask) discussion = null;
        newestTaskId = latestTask;
        bool retrying = progress != null && progress.TryGetValue("retrying", out raw) && true.Equals(raw);
        queueSummary = autonomous ? "自主 · 排队 " + Number(progress, "queued") + (waiting ? " · 等待成员" : "") : "";
        if (focusTask == null)
        {
            progressTitle.Text = total > 0 ? "当前对话任务" : taskSnapshotReady ? "暂无任务" : "暂无进度数据";
            bool managed = progress != null && progress.TryGetValue("managed", out raw) && true.Equals(raw);
            fullSummary = compactSummary = total > 0 ? "打开任务详情查看分工和备注" : managed ? "广播 /协作 目标，或手动建任务" : "在任务详情中创建任务";
        }
        else
        {
            string phase = Value(focusTask, "phase");
            string title = (queuedFocus ? "已排队" : TaskPhase(focusTask)) + (retrying ? " · 重试中" : "");
            long revision = Number(focusTask, "revision");
            if (revision > 0) title += " · 第 " + revision + " 次返工";
            string taskName = Snippet(Value(focusTask, "title"), 160);
            if (taskName.StartsWith("【网页实测】", StringComparison.Ordinal)) taskName = taskName.Substring(6).TrimStart();
            progressTitle.Text = "#" + Value(focusTask, "id") + "  " + title + "  ·  " + taskName;
            if (!HighContrast) progressTitle.ForeColor = phase == "blocked" ? Color.FromArgb(155, 59, 26) : ink;
            string detail = Snippet(Value(focusTask, "detail"), 160);
            string owner = Value(focusTask, "ownerName");
            string summary = owner == "" ? "" : "负责人 " + owner;
            if (managedTask)
            {
                string drafts = milestones > 0 ? "交稿不代表验收 · 点任务详情看分工" : "正在分解目标";
                summary = drafts + (summary == "" || drafts == "" ? "" : "   ·   ") + summary;
            }
            else if (phase == "blocked" || phase == "stopped") summary = detail == "" ? "查看任务详情" : detail;
            else if (phase == "open") summary = "待认领 " + Number(progress, "open") + " 项   ·   可在任务详情中认领或指派";
            else if (detail != "") summary += (summary == "" ? "" : "   ·   ") + detail;
            else if (summary == "") summary = "已认领 " + Number(progress, "claimed") + " 项   ·   待认领 " + Number(progress, "open") + " 项";
            compactSummary = phase == "open" ? "可在任务详情中认领或指派" : summary;
            fullSummary = summary;
            if (retrying && detail != "") compactSummary = fullSummary = detail;
        }
        if (autonomous)
        {
            if (waiting || focusTask == null) compactSummary = fullSummary = queueSummary;
            else
            {
                compactSummary = queueSummary + " · " + compactSummary;
                fullSummary = queueSummary + "   ·   " + fullSummary;
            }
        }
        UpdateProgressSummary();
        if (taskDialog != null) RenderTaskList(taskDialogConversationId != activeConversationId);
    }

    private static void AppendItems(StringBuilder text, Dictionary<string,object> task)
    {
        int n = 0;
        foreach (var row in Rows(task, "items"))
        {
            text.Append(++n).Append(". [").Append(Value(row,"state")).Append("] ").Append(Value(row,"owner")).Append(" · ").AppendLine(Value(row,"action"));
            text.Append("    验收：").Append(Value(row,"check"));
            if (Value(row,"evidence") != "") text.Append("  ·  依据：").Append(Value(row,"evidence"));
            text.AppendLine();
        }
        if (n > 0) text.AppendLine();
    }

    private static readonly string locationIndex = Path.Combine(Application.StartupPath, "result-locations.tsv");
    private static string HashText(byte[] digest) { return BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant(); }
    private static string VerifiedLocation(string key)
    {
        if (!File.Exists(locationIndex)) return null;
        string found = null;
        foreach (string line in File.ReadLines(locationIndex))
        {
            string[] entry = line.Split('\t');
            if (entry.Length == 3 && entry[0] == key) found = line;
        }
        if (found == null) return null;
        string[] fields = found.Split('\t');
        string path = fields[2];
        if (!System.Text.RegularExpressions.Regex.IsMatch(path, @"^[A-Za-z]:\\") || !File.Exists(path) || new FileInfo(path).Length > 10485760) return "";
        using (var sha = System.Security.Cryptography.SHA256.Create())
        using (var stream = File.OpenRead(path)) return HashText(sha.ComputeHash(stream)) == fields[1] ? path : "";
    }

    private void ShowResults()
    {
        long room = activeConversationId;
        var tasks = new List<Dictionary<string,object>>();
        foreach (var task in taskRowsById.Values) if (Value(task,"status") == "done") tasks.Add(task);
        if (tasks.Count == 0) return;
        tasks.Sort(delegate(Dictionary<string,object> a, Dictionary<string,object> b) { return String.CompareOrdinal(Value(b,"updatedAt"), Value(a,"updatedAt")); });
        using (var dialog = new Form { Name = "ResultsDialog", Text = "任务成果 · 对话 #" + room, Font = Font, BackColor = Color.White, ForeColor = ink,
            StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96,96),
            Size = new Size(820,570), MinimumSize = new Size(580,440), Padding = new Padding(18), ShowInTaskbar = false })
        {
            var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 8, Dock = DockStyle.Fill, Margin = Padding.Empty };
            foreach (int height in new int[] { 32, 35, 0, 32, 34, 26, 40, 36 })
                layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.Absolute,height));
            var list = Identify(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill }, "ResultTasks", "已完成任务");
            foreach (var task in tasks) list.Items.Add("#" + Value(task,"id") + "   " + Snippet(Value(task,"title"),160));
            var header = new Label { Dock = DockStyle.Fill, Font = new Font(Font,FontStyle.Bold), ForeColor = green, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
            var body = Identify(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None, ForeColor = ink, BackColor = Color.FromArgb(244,248,249) }, "ResultBody", "完成说明、原始目标与逐项验收");
            var origin = new Label { Dock = DockStyle.Fill, ForeColor = muted, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
            var files = Identify(new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList }, "ResultFiles", "交付附件");
            var location = Identify(new TextBox { Multiline = true, Dock = DockStyle.Fill, ReadOnly = true, ForeColor = ink, BackColor = Color.White, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical }, "ResultLocation", "本机保存位置");
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            var save = MakeToolbarButton("ResultSave", "另存为…", true, 100);
            var folder = MakeToolbarButton("ResultFolder", "打开所在文件夹", false, 140);
            var close = MakeToolbarButton("ResultClose", "关闭", false, 82);
            close.DialogResult = DialogResult.Cancel;
            dialog.CancelButton = close;
            buttons.Controls.AddRange(new Control[] { save, folder, close });
            layout.Controls.AddRange(new Control[] { list, header, body, origin, files, new Label { Text = "本机保存位置", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = muted }, location, buttons });
            dialog.Controls.Add(layout);
            var attachments = new List<Dictionary<string,object>>();
            int generation = 0;
            string key = null;
            Action locate = delegate {
                folder.Enabled = false;
                try {
                    string path = VerifiedLocation(key);
                    folder.Enabled = !String.IsNullOrEmpty(path);
                    location.Text = folder.Enabled ? path : path == "" ? "原文件已移动或内容已变更，无法确认原位置。" :
                        attachments.Count == 0 ? "无已核实的本机文件。备注中的路径仅供参考。" : "文件保存在聊天室附件中。点击「另存为」选择本机位置。";
                } catch (Exception ex) { location.Text = FriendlyError(ex); }
            };
            files.SelectedIndexChanged += delegate {
                int n = files.SelectedIndex;
                if (n < 0) return;
                save.Enabled = attachments.Count > 0;
                if (save.Enabled) key = Value(attachments[n],"id");
                locate();
            };
            list.SelectedIndexChanged += async delegate {
                int token = ++generation;
                var task = tasks[list.SelectedIndex];
                string id = Value(task,"id"), stamp = Value(task,"updatedAt"), note = Value(task,"note");
                string prefix = "【交付】任务 #" + id + " · ";
                if (note.StartsWith(prefix, StringComparison.Ordinal)) note = note.Substring(prefix.Length);
                header.Text = "完成说明   ·   " + DisplayName(Value(task,"owner")) + "   ·   " + DateText(stamp);
                var detail = new StringBuilder().AppendLine(note == "" ? "未填写完成说明。" : note).AppendLine().AppendLine("原始目标");
                string brief = Value(task,"description");
                if (!brief.StartsWith(Value(task,"title"), StringComparison.Ordinal)) detail.AppendLine(Value(task,"title"));
                detail.AppendLine(brief).AppendLine();
                AppendItems(detail,task);
                body.Text = detail.ToString().Replace("\r\n","\n").Replace("\n","\r\n");
                body.Select(0,0);
                save.Enabled = folder.Enabled = files.Enabled = false;
                files.Items.Clear(); attachments.Clear(); location.Clear();
                origin.Text = "正在读取交付记录…";
                key = room + ":" + stamp;
                try {
                    var data = await RequestAsync("api/admin/tasks/" + id + "/result", null);
                    if (dialog.IsDisposed || token != generation) return;
                    if (room != activeConversationId || stamp != Value(data,"updatedAt")) { origin.Text = "任务已变更，请重新打开成果。"; return; }
                    foreach (var file in Rows(data,"attachments")) {
                        attachments.Add(file);
                        files.Items.Add(Value(file,"name") + "   ·   " + Number(file,"size").ToString("N0") + " 字节");
                    }
                    files.Enabled = attachments.Count > 0;
                    origin.Text = files.Enabled ? "对话 #" + room + "   /   交付消息 #" + Value(data,"messageId") + "   ·   " + attachments.Count + " 个附件" : "对话 #" + room + "   /   任务备注";
                    if (!files.Enabled) files.Items.Add("没有关联的交付附件");
                    files.SelectedIndex = 0;
                } catch (Exception ex) { if (!dialog.IsDisposed && token == generation) origin.Text = "读取失败：" + FriendlyError(ex); }
            };
            save.Click += async delegate {
                var file = attachments[files.SelectedIndex];
                save.Enabled = list.Enabled = files.Enabled = false;
                await SaveAttachmentAsync(key,Value(file,"name"),dialog);
                if (dialog.IsDisposed) return;
                save.Enabled = list.Enabled = files.Enabled = true;
                locate();
            };
            folder.Click += delegate {
                locate();
                if (!folder.Enabled) return;
                try { Process.Start(new ProcessStartInfo(Path.GetDirectoryName(location.Text)) { UseShellExecute = true, Verb = "open" }); }
                catch (Exception ex) { MessageBox.Show(dialog,FriendlyError(ex),"打开文件夹"); }
            };
            dialog.Shown += delegate { list.SelectedIndex = 0; };
            dialog.ShowDialog(this);
        }
    }

    private void ShowTasksDialog()
    {
        if (taskDialog != null && !taskDialog.IsDisposed)
        {
            if (taskDialog.WindowState == FormWindowState.Minimized) taskDialog.WindowState = FormWindowState.Normal;
            taskDialog.Activate();
            RenderTaskList(true);
            return;
        }
        taskDialog = new Form { Name = "TasksDialog", Text = "协作任务", StartPosition = FormStartPosition.CenterScreen, AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96F, 96F), Size = new Size(880, 680), MinimumSize = new Size(680, 500), Font = Font, ForeColor = ink, BackColor = Color.White, Padding = new Padding(16), ShowInTaskbar = false };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 56));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        var createRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 4) };
        createRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        createRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
        taskTitleInput = Identify(new TextBox { Dock = DockStyle.Fill, MaxLength = 160, Margin = new Padding(0, 0, 8, 0) }, "TaskTitleInput", "任务标题");
        taskTitleInput.HandleCreated += delegate { SendMessage(taskTitleInput.Handle, 0x1501, (IntPtr)1, "新任务标题"); };
        taskCreateButton = MakeButton("TaskCreateButton", "创建任务", true);
        taskCreateButton.Dock = DockStyle.Fill;
        taskCreateButton.Margin = Padding.Empty;
        taskCreateButton.Click += async delegate { await CreateTaskAsync(taskTitleInput.Text, taskDescriptionInput.Text); };
        createRow.Controls.Add(taskTitleInput, 0, 0);
        createRow.Controls.Add(taskCreateButton, 1, 0);

        taskDescriptionInput = Identify(new TextBox { Dock = DockStyle.Fill, Multiline = true, MaxLength = 8000, ScrollBars = ScrollBars.Vertical, Margin = new Padding(0, 0, 0, 6) }, "TaskDescriptionInput", "任务说明（可选）");

        taskList = Identify(new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, BorderStyle = BorderStyle.FixedSingle }, "TaskList", "任务列表");
        taskList.ShowItemToolTips = true;
        taskList.Columns.Add("编号", Scaled(66));
        taskList.Columns.Add("标题", Scaled(240));
        taskList.Columns.Add("状态", Scaled(84));
        taskList.Columns.Add("负责人", Scaled(116));
        taskList.Columns.Add("更新", Scaled(164));
        taskList.SelectedIndexChanged += delegate { UpdateTaskSelection(); };
        taskList.Resize += delegate { if (taskList != null && taskList.Columns.Count > 1) taskList.Columns[1].Width = Math.Max(Scaled(96), taskList.ClientSize.Width - Scaled(434) - SystemInformation.VerticalScrollBarWidth); };
        taskDetail = Identify(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = Color.FromArgb(237, 246, 245), ForeColor = ink, Margin = new Padding(3, 8, 3, 8) }, "TaskDetail", "任务详情与成员进展");
        taskNoteInput = Identify(new TextBox { Dock = DockStyle.Fill, Multiline = true, MaxLength = 8000, ScrollBars = ScrollBars.Vertical, Margin = new Padding(0, 0, 0, 6) }, "TaskNoteInput", "本次操作备注（可选）");
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Padding.Empty };
        taskClaimButton = MakeToolbarButton("TaskClaimButton", "认领", false, 74);
        taskClaimButton.Click += async delegate { await ChangeTaskAsync("claim"); };
        taskReleaseButton = MakeToolbarButton("TaskReleaseButton", "释放", false, 74);
        taskReleaseButton.Click += async delegate { await ChangeTaskAsync("release"); };
        taskCompleteButton = MakeToolbarButton("TaskCompleteButton", "完成", true, 74);
        taskCompleteButton.Click += async delegate { await ChangeTaskAsync("complete"); };
        taskReopenButton = MakeToolbarButton("TaskReopenButton", "重新打开", false, 92);
        taskReopenButton.Click += async delegate { await ChangeTaskAsync("reopen"); };
        taskAssignButton = MakeToolbarButton("TaskAssignButton", "指派", false, 74);
        taskAssignButton.Click += async delegate { await AssignSelectedTaskAsync(); };
        taskDeleteButton = MakeToolbarButton("TaskDeleteButton", "删除", false, 74);
        taskDeleteButton.Click += async delegate { await DeleteSelectedTaskAsync(); };
        var refresh = MakeToolbarButton("TaskRefreshButton", "刷新", false, 74);
        refresh.Click += async delegate { await RefreshAsync(); };
        var close = MakeToolbarButton("TaskCloseButton", "关闭", false, 74);
        close.Margin = Padding.Empty;
        close.Click += delegate { if (taskDialog != null) taskDialog.Close(); };
        actions.Controls.Add(taskClaimButton);
        actions.Controls.Add(taskReleaseButton);
        actions.Controls.Add(taskCompleteButton);
        actions.Controls.Add(taskReopenButton);
        actions.Controls.Add(taskAssignButton);
        actions.Controls.Add(taskDeleteButton);
        actions.Controls.Add(refresh);
        actions.Controls.Add(close);

        foreach (Control button in actions.Controls) button.Width -= 8;
        taskDialogTitle = new Label { Dock = DockStyle.Fill, ForeColor = muted, UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Text = "当前对话任务" };
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        header.Controls.Add(taskDialogTitle, 0, 0);
        header.Controls.Add(createRow, 0, 1);
        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(TaskField("任务说明", taskDescriptionInput), 0, 1);
        layout.Controls.Add(taskList, 0, 2);
        layout.Controls.Add(taskDetail, 0, 3);
        layout.Controls.Add(TaskField("操作备注", taskNoteInput), 0, 4);
        layout.Controls.Add(actions, 0, 5);
        taskDialog.Controls.Add(layout);
        taskDialog.FormClosed += delegate
        {
            taskDialog = null;
            taskList = null;
            taskTitleInput = taskDescriptionInput = taskNoteInput = taskDetail = null;
            taskDialogTitle = null;
            taskCreateButton = taskClaimButton = taskReleaseButton = taskCompleteButton = taskReopenButton = taskAssignButton = taskDeleteButton = null;
        };
        WatchSystemPalette(taskDialog);
        UpdateSystemPalette(taskDialog);
        taskDialog.Show(this);
        Rectangle area = Screen.FromControl(this).WorkingArea;
        taskDialog.Size = new Size(Math.Min(area.Width, taskDialog.Width), Math.Min(area.Height, taskDialog.Height));
        taskDialog.Location = new Point(area.Left + (area.Width - taskDialog.Width) / 2, area.Top + (area.Height - taskDialog.Height) / 2);
        RenderTaskList(true);
        if (taskList.Items.Count == 0) taskTitleInput.Focus(); else taskList.Focus();
    }

    private Control TaskField(string title, TextBox input)
    {
        var row = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(0, 0, 0, 6) };
        row.Controls.Add(input);
        row.Controls.Add(new Label { Text = title, Dock = DockStyle.Left, Width = 70, TextAlign = ContentAlignment.MiddleLeft, ForeColor = muted });
        return row;
    }

    private void RenderTaskList(bool navigate)
    {
        taskDialogConversationId = activeConversationId;
        taskDialogTitle.Text = !connected && !rendering ? "连接异常，显示上次同步数据 · " + groupTitle.Text :
            (queueSummary == "" ? "" : queueSummary + " · 新建任务将自动执行    ") + groupTitle.Text + "    ·    " + progressCount.Text + "    " + progressReport.Text;
        var rows = new List<string[]>(taskRowsById.Count);
        foreach (var task in taskRowsById.Values)
        {
            string key = Value(task, "id"), owner = Value(task, "owner");
            bool focus = focusTask != null && key == Value(focusTask, "id");
            rows.Add(new[] { key, "#" + key, Snippet(Value(task, "title"), 160), focus ? TaskPhase(focusTask) : TaskStatusText(Value(task, "status")),
                owner == "" ? "未认领" : DisplayName(owner), DateText(Value(task, "updatedAt")) });
        }
        ReconcileList(taskList, rows);
        if (navigate && rows.Count > 0)
        {
            var item = focusTask == null ? taskList.Items[taskList.Items.Count - 1] : taskList.Items[Value(focusTask, "id")];
            if (item != null) { item.Selected = item.Focused = true; item.EnsureVisible(); }
        }
        UpdateTaskSelection();
    }

    private bool TaskReady
    {
        get { return taskDialog != null && taskDialogConversationId == activeConversationId && taskSnapshotReady && connected && !mutating && !stopping && !handingOff; }
    }

    private bool IsManagedTask(long id)
    {
        return managedTask && Number(focusTask, "id") == id;
    }

    private bool CanEditTask(long id)
    {
        return TaskReady && taskRowsById.ContainsKey(id) && !IsManagedTask(id);
    }

    private void UpdateTaskButtons()
    {
        if (taskDialog == null) return;
        long id;
        Dictionary<string, object> task = null;
        if (taskList.SelectedItems.Count > 0 && Int64.TryParse(taskList.SelectedItems[0].Name, out id) && CanEditTask(id)) taskRowsById.TryGetValue(id, out task);
        string status = task == null ? "" : Value(task, "status");
        taskCreateButton.Enabled = TaskReady;
        taskClaimButton.Enabled = status == "open";
        taskReleaseButton.Enabled = taskCompleteButton.Enabled = status == "claimed";
        taskReopenButton.Enabled = status == "done";
        taskAssignButton.Enabled = status == "open" || status == "claimed";
        taskDeleteButton.Enabled = task != null;
        taskNoteInput.ReadOnly = task == null;
    }

    private void UpdateTaskSelection()
    {
        if (taskDialog == null) return;
        UpdateTaskButtons();
        long id;
        Dictionary<string, object> task;
        if (taskList.SelectedItems.Count == 0 || !Int64.TryParse(taskList.SelectedItems[0].Name, out id) || !taskRowsById.TryGetValue(id, out task))
        {
            taskDetail.Text = taskList.Items.Count == 0 ? "暂无任务，可在上方创建。" : "选择任务查看详情。";
            return;
        }
        bool focus = focusTask != null && id == Number(focusTask, "id");
        var text = new StringBuilder();
        AppendItems(text, focus && managedTask ? focusTask : task);
        text.Append('#').Append(id).Append("   ").Append(focus ? TaskPhase(focusTask) : TaskStatusText(Value(task, "status")));
        if (IsManagedTask(id)) text.Append("   ·   协作中，只读。如需手动修改，请先广播 /停止协作");
        text.AppendLine();
        if (focus)
        {
            if (IsManagedTask(id))
            {
                text.Append("分工 → 制作 → 整合 → 复核 → 交付     初稿 ").Append(Number(focusTask, "drafts")).Append('/').Append(Number(focusTask, "teamSize"));
                if (Number(focusTask, "revision") > 0) text.Append("   ·   第 ").Append(Number(focusTask, "revision")).Append(" 次返工");
                text.AppendLine();
            }
            if (Value(focusTask, "detail") != "") text.AppendLine(Value(focusTask, "detail"));
            foreach (var member in Rows(focusTask, "members"))
            {
                object submitted;
                text.Append(Value(member, "name")).Append(member.TryGetValue("submitted", out submitted) && true.Equals(submitted) ? "   已交初稿" : "   未交初稿");
                if (Value(member, "part") != "") text.Append("   ·   ").Append(Value(member, "part"));
                text.AppendLine();
            }
        }
        text.AppendLine(Value(task, "title"));
        text.Append("创建：").Append(DisplayName(Value(task, "createdBy"))).Append("   ·   更新：").AppendLine(DateText(Value(task, "updatedAt")));
        string description = Value(task, "description"), note = Value(task, "note");
        if (description != "" && description != Value(task, "title")) text.Append("说明：").AppendLine(description);
        if (note != "" && (!focus || note != Value(focusTask, "detail"))) text.Append("最新备注：").AppendLine(note);
        string detail = text.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (taskDetail.Text != detail) taskDetail.Text = detail;
    }

    private async Task CreateTaskAsync(string title, string description)
    {
        if (!TaskReady || String.IsNullOrWhiteSpace(title)) return;
        long room = activeConversationId;
        Form dialog = taskDialog;
        await MutateAsync("api/tasks", new { title = title.Trim(), description = description ?? "", conversationId = room }, "任务已创建。", delegate
        {
            discussion = null;
            if (dialog != taskDialog || room != activeConversationId || taskTitleInput.Text != title || taskDescriptionInput.Text != description) return;
            taskTitleInput.Clear();
            taskDescriptionInput.Clear();
        }, delegate { return room == activeConversationId && dialog == taskDialog; });
    }

    private async Task AssignSelectedTaskAsync()
    {
        if (taskList == null || taskList.SelectedItems.Count == 0 || stopping) return;
        long id;
        if (!Int64.TryParse(taskList.SelectedItems[0].Name, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return;
        if (!CanEditTask(id)) return;
        var members = new List<KeyValuePair<string, string>>();
        foreach (AgentData agent in agents.Values) if (agent.Status == "active") members.Add(new KeyValuePair<string, string>(agent.Id, agent.Name));
        if (members.Count == 0)
        {
            MessageBox.Show(this, "当前没有可指派的已批准成员。", "指派任务", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        members.Sort(delegate(KeyValuePair<string, string> left, KeyValuePair<string, string> right) { return StringComparer.CurrentCultureIgnoreCase.Compare(left.Value, right.Value); });
        Dictionary<string, object> task;
        string currentOwner = taskRowsById.TryGetValue(id, out task) ? Value(task, "owner") : "";
        string ownerId = PromptForMember("指派任务 #" + id.ToString(CultureInfo.InvariantCulture), members, currentOwner);
        if (String.IsNullOrEmpty(ownerId)) return;
        await AssignTaskAsync(id, ownerId);
    }

    private string PromptForMember(string caption, List<KeyValuePair<string, string>> members, string selectedId)
    {
        using (var dialog = new Form
        {
            Text = caption,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            Font = Font,
            ClientSize = new Size(400, 136),
            Padding = new Padding(16),
        })
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            var label = new Label { Text = "选择负责成员", Dock = DockStyle.Fill, ForeColor = ink, TextAlign = ContentAlignment.MiddleLeft };
            var combo = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = "Value", ValueMember = "Key", DataSource = members };
            for (int index = 0; index < members.Count; index++) if (members[index].Key == selectedId) combo.SelectedIndex = index;
            if (combo.SelectedIndex < 0) combo.SelectedIndex = 0;
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
            var save = new Button { Text = "指派", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(76, 30) };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(76, 30) };
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            layout.Controls.Add(label, 0, 0);
            layout.Controls.Add(combo, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
            dialog.Controls.Add(layout);
            dialog.AcceptButton = save;
            dialog.CancelButton = cancel;
            return dialog.ShowDialog(this) == DialogResult.OK && combo.SelectedValue is string ? (string)combo.SelectedValue : null;
        }
    }

    private async Task WriteTaskAsync(long id, string path, object body, string success, string note)
    {
        if (!CanEditTask(id)) return;
        Form dialog = taskDialog;
        long room = activeConversationId;
        await MutateAsync(path, body, success, delegate
        {
            if (note != null && dialog == taskDialog && room == activeConversationId && taskNoteInput.Text == note) taskNoteInput.Clear();
        }, delegate { return room == activeConversationId && dialog == taskDialog && taskRowsById.ContainsKey(id) && !IsManagedTask(id); });
    }

    private async Task AssignTaskAsync(long taskId, string ownerId)
    {
        if (String.IsNullOrEmpty(ownerId)) return;
        await WriteTaskAsync(taskId, "api/admin/tasks/" + taskId.ToString(CultureInfo.InvariantCulture) + "/assign", new { owner = ownerId }, "任务已指派。", null);
    }

    private async Task DeleteSelectedTaskAsync()
    {
        if (taskList == null || taskList.SelectedItems.Count == 0 || stopping) return;
        long id;
        if (!Int64.TryParse(taskList.SelectedItems[0].Name, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return;
        if (!CanEditTask(id)) return;
        string title = taskList.SelectedItems[0].SubItems.Count > 1 ? taskList.SelectedItems[0].SubItems[1].Text : "";
        if (MessageBox.Show(this, "删除任务 #" + id.ToString(CultureInfo.InvariantCulture) + (String.IsNullOrEmpty(title) ? "？" : "「" + title + "」？") + "\r\n删除后不可恢复。", "删除任务", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        await DeleteTaskAsync(id);
    }

    private async Task DeleteTaskAsync(long id)
    {
        await WriteTaskAsync(id, "api/admin/tasks/" + id.ToString(CultureInfo.InvariantCulture) + "/delete", new { }, "任务已删除。", null);
    }

    private async Task ChangeTaskAsync(string action)
    {
        long id;
        if (!TaskReady || taskList.SelectedItems.Count == 0 || !Int64.TryParse(taskList.SelectedItems[0].Name, out id)) return;
        string note = taskNoteInput.Text;
        await WriteTaskAsync(id, "api/tasks/" + id.ToString(CultureInfo.InvariantCulture), new { action, note, conversationId = activeConversationId }, "任务已更新。", note);
    }

    private void ShowSearchDialog(string presetSender = null)
    {
        if (searchDialog != null && !searchDialog.IsDisposed) { searchDialog.Activate(); if (searchInput != null) searchInput.Focus(); return; }
        searchDialog = new Form { Name = "SearchDialog", Text = "搜索消息", StartPosition = FormStartPosition.CenterParent, Size = new Size(760, 520), MinimumSize = new Size(560, 340), Font = Font, BackColor = Color.White, Padding = new Padding(18), ShowInTaskbar = false };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        searchInput = Identify(new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 0, 8, 4), MaxLength = 200 }, "SearchInput", "搜索关键词");
        searchSender = Identify(new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 0, 8, 4), DisplayMember = "Value", ValueMember = "Key" }, "SearchSender", "发送者筛选");
        var senders = new List<KeyValuePair<string, string>>();
        senders.Add(new KeyValuePair<string, string>("", "全部成员"));
        senders.Add(new KeyValuePair<string, string>("admin", "管理员"));
        foreach (AgentData agent in agents.Values) if (agent.Status != "revoked") senders.Add(new KeyValuePair<string, string>(agent.Id, agent.Name));
        senders.Sort(delegate(KeyValuePair<string, string> left, KeyValuePair<string, string> right) { return StringComparer.CurrentCultureIgnoreCase.Compare(left.Value, right.Value); });
        searchSender.Items.Clear();
        foreach (KeyValuePair<string, string> sender in senders) searchSender.Items.Add(sender);
        int allSendersIndex = senders.FindIndex(delegate(KeyValuePair<string, string> item) { return item.Key.Length == 0; });
        if (allSendersIndex >= 0 && allSendersIndex < searchSender.Items.Count) searchSender.SelectedIndex = allSendersIndex;
        var go = MakeButton("SearchGoButton", "搜索", true);
        go.Dock = DockStyle.Fill;
        go.Margin = new Padding(0, 0, 8, 4);
        go.Click += async delegate { await SearchMessagesAsync(); };
        var close = MakeButton("SearchCloseButton", "关闭", false);
        close.Dock = DockStyle.Fill;
        close.Margin = new Padding(0, 0, 0, 4);
        close.Click += delegate { if (searchDialog != null) searchDialog.Close(); };
        bar.Controls.Add(searchInput, 0, 0);
        bar.Controls.Add(searchSender, 1, 0);
        bar.Controls.Add(go, 2, 0);
        bar.Controls.Add(close, 3, 0);
        var host = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        searchResults = Identify(new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, BorderStyle = BorderStyle.FixedSingle }, "SearchResults", "搜索结果");
        searchResults.Columns.Add("时间", 140);
        searchResults.Columns.Add("发送者", 150);
        searchResults.Columns.Add("摘要", 380);
        searchResults.Columns.Add("#", 60, HorizontalAlignment.Right);
        searchResults.DoubleClick += async delegate { await OpenSearchSelectionAsync(); };
        searchResults.KeyDown += async delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await OpenSearchSelectionAsync(); } };
        searchEmpty = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = muted, Text = "输入关键词搜索当前对话；双击结果定位。", BackColor = Color.FromArgb(246, 248, 251) };
        host.Controls.Add(searchResults);
        host.Controls.Add(searchEmpty);
        searchEmpty.BringToFront();
        var hint = new Label { Dock = DockStyle.Fill, ForeColor = muted, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Text = "搜索当前对话内可见消息（最多 100 条）；@ 与私信按当前身份可见范围过滤。" };
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(host, 0, 1);
        layout.Controls.Add(hint, 0, 2);
        searchDialog.Controls.Add(layout);
        searchDialog.FormClosed += delegate { searchDialog = null; searchInput = null; searchSender = null; searchResults = null; searchEmpty = null; };
        searchInput.KeyDown += async delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchMessagesAsync(); } };
        WatchSystemPalette(searchDialog);
        UpdateSystemPalette(searchDialog);
        searchDialog.Show(this);
        searchInput.Focus();
        if (!String.IsNullOrEmpty(presetSender) && searchSender != null)
        {
            searchSender.SelectedValue = presetSender;
            var ignored = SearchMessagesAsync();
        }
    }

    private async Task SearchMessagesAsync()
    {
        if (searchInput == null || searchResults == null || searchEmpty == null || stopping) return;
        string query = searchInput.Text.Trim();
        string senderValue = searchSender == null || searchSender.SelectedValue == null ? "" : Convert.ToString(searchSender.SelectedValue, CultureInfo.InvariantCulture);
        if (query.Length == 0 && String.IsNullOrEmpty(senderValue)) return;
        long conversationId = activeConversationId;
        if (conversationId <= 0) return;
        try
        {
            string fromValue = senderValue;
            string fromQuery = String.IsNullOrEmpty(fromValue) ? "" : "&from=" + Uri.EscapeDataString(fromValue);
            Dictionary<string, object> page = await RequestAsync("api/messages/search?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture) + "&q=" + Uri.EscapeDataString(query) + fromQuery + "&limit=100", null);
            if (searchDialog == null || searchDialog.IsDisposed) return;
            if (Number(page, "conversationId") != conversationId)
            {
                searchEmpty.Text = "对话已切换，请重新搜索。";
                searchEmpty.Visible = true;
                return;
            }
            searchConversationId = conversationId;
            searchResults.BeginUpdate();
            try
            {
                searchResults.Items.Clear();
                foreach (Dictionary<string, object> row in Rows(page, "messages"))
                {
                    var item = new ListViewItem(DateText(Value(row, "createdAt"))) { Name = Value(row, "id") };
                    item.SubItems.Add(DisplayName(Value(row, "from")));
                    item.SubItems.Add(Snippet(Value(row, "text"), 100));
                    item.SubItems.Add("#" + Value(row, "id"));
                    searchResults.Items.Add(item);
                }
            }
            finally { searchResults.EndUpdate(); }
            searchEmpty.Text = searchResults.Items.Count == 0 ? "没有匹配的消息。" : "";
            searchEmpty.Visible = searchResults.Items.Count == 0;
        }
        catch (Exception ex)
        {
            if (searchEmpty != null && !searchEmpty.IsDisposed)
            {
                searchEmpty.Text = "搜索失败：" + FriendlyError(ex);
                searchEmpty.Visible = true;
            }
        }
    }

    private async Task OpenSearchSelectionAsync()
    {
        if (searchResults == null || searchResults.SelectedItems.Count == 0) return;
        long messageId;
        if (!Int64.TryParse(searchResults.SelectedItems[0].Name, NumberStyles.None, CultureInfo.InvariantCulture, out messageId)) return;
        long conversationId = searchConversationId;
        if (searchDialog != null && !searchDialog.IsDisposed) searchDialog.Close();
        await JumpToMessageAsync(conversationId, messageId);
    }

    private async Task JumpToMessageAsync(long conversationId, long messageId)
    {
        if (conversationId <= 0 || messageId <= 0 || stopping || loadingHistory) return;
        if (conversationId != activeConversationId)
        {
            await ChangeConversationAsync(conversationId);
            if (conversationId != activeConversationId) return;
        }
        loadingHistory = true;
        try
        {
            Dictionary<string, object> page = await RequestAsync("api/messages?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture) + "&before=" + (messageId + 1).ToString(CultureInfo.InvariantCulture) + "&limit=20", null);
            if (activeConversationId != conversationId || Number(page, "conversationId") != conversationId) return;
            var rows = new List<Dictionary<string, object>>();
            foreach (Dictionary<string, object> item in Rows(page, "messages"))
            {
                if (Number(item, "conversationId") != conversationId) throw new ChatClientException("搜索结果所属对话不一致。");
                rows.Add(item);
            }
            if (rows.Count == 0)
            {
                SetStatus("未找到该消息，可能已被删除。", true);
                return;
            }
            if (Number(rows[rows.Count - 1], "id") != messageId) { SetStatus("该消息已被删除。", true); return; }
            ReplacePage(rows, Number(page, "earliest_available_id"), true, true);
            SetStatus("已定位到消息 #" + messageId.ToString(CultureInfo.InvariantCulture) + "。", false);
        }
        catch (Exception ex)
        {
            if (!stopping) SetStatus("定位消息失败 · " + FriendlyError(ex), true);
        }
        finally { loadingHistory = false; suppressAttention = false; }
    }

    private void NoteNewMessages(int count)
    {
        if (count <= 0 || suppressAttention || IsDisposed) return;
        attentionCount += count;
        if (!ContainsFocus || WindowState == FormWindowState.Minimized) UpdateAttention();
        else ClearAttention();
    }

    private void UpdateAttention()
    {
        if (attentionCount <= 0) return;
        string title = baseTitle + " (" + attentionCount.ToString(CultureInfo.InvariantCulture) + ")";
        if (Text != title) Text = title;
        if (!attentionFlashing && IsHandleCreated)
        {
            var info = new FLASHWINFO { Size = (uint)Marshal.SizeOf(typeof(FLASHWINFO)), Handle = Handle, Flags = FLASHW_TRAY | FLASHW_TIMERNOFG, Count = 0, Timeout = 0 };
            FlashWindowEx(ref info);
            attentionFlashing = true;
        }
    }

    private void ClearAttention()
    {
        attentionCount = 0;
        if (Text != baseTitle) Text = baseTitle;
        if (attentionFlashing && IsHandleCreated)
        {
            var info = new FLASHWINFO { Size = (uint)Marshal.SizeOf(typeof(FLASHWINFO)), Handle = Handle, Flags = FLASHW_STOP, Count = 0, Timeout = 0 };
            FlashWindowEx(ref info);
        }
        attentionFlashing = false;
    }

    private void WireEvents()
    {
        Shown += async delegate
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
            poll.Start();
            SetConversationLoading(true, "正在连接");
            try { await RefreshAsync(); if (!String.IsNullOrEmpty(restoredWarning)) { errorLabel.Text = restoredWarning; errorLabel.AccessibleName = restoredWarning; errorLabel.Visible = true; } } finally { SetConversationLoading(false, null); }
        };
        poll.Tick += async delegate { await RefreshAsync(); };
        Activated += delegate { ClearAttention(); };
        newConversationButton.Click += async delegate { await ChangeConversationAsync(0); };
        conversationList.SelectedIndexChanged += async delegate
        {
            if (rendering || mutating || suppressConversationSelection || !connected || conversationList.SelectedItems.Count == 0) return;
            long id;
            if (Int64.TryParse(conversationList.SelectedItems[0].Name, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != activeConversationId)
                await ChangeConversationAsync(id);
        };
        conversationList.MouseUp += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right || mutating || stopping || !connected) return;
            ListViewItem item = conversationList.GetItemAt(e.X, e.Y);
            if (item == null) return;
            long id;
            if (!Int64.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return;
            string current = item.Text.StartsWith("● ", StringComparison.Ordinal) ? item.Text.Substring(2) : item.Text;
            var menu = new ContextMenuStrip();
            menu.Items.Add("重命名对话", null, async delegate
            {
                string title = PromptForText("重命名对话", "新的对话标题", current, 80);
                if (!String.IsNullOrWhiteSpace(title)) await RenameConversationAsync(id, title);
            });
            menu.Items.Add("导出对话为 Markdown…", null, async delegate { await ExportConversationAsync(id, current); });
            menu.Closed += delegate { menu.Dispose(); };
            menu.Show(conversationList, e.Location);
        };
        recipientBox.SelectedIndexChanged += delegate { UpdateButtons(); };
        messageInput.TextChanged += delegate { UpdateSendButton(); if (!mentionInserting) UpdateMentionMenu(); };
        messageInput.Leave += delegate
        {
            if (IsDisposed || Disposing) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (mentionList != null && !mentionList.Focused && !mentionList.ContainsFocus) HideMentionMenu();
                });
            }
            catch (InvalidOperationException) { }
        };
        registrationButton.Click += async delegate { await MutateAsync("api/admin/registration", new { open = !registrationOpen }, "登记状态已更新。", null); };
        bulkApproveButton.Click += async delegate { await BulkChangeAgentsAsync("approve"); };
        bulkRevokeButton.Click += async delegate
        {
            int count = memberRows.Count;
            if (count == 0) return;
            if (MessageBox.Show(this, "将撤销全部 " + count + " 名成员，并释放其未完成任务。此操作不可恢复，继续？", "全部撤销", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                await BulkChangeAgentsAsync("revoke");
        };
        sendButton.Click += async delegate { await SendMessageAsync(); };
        attachmentButton.Click += delegate { SelectAttachments(); };
        messageInput.KeyDown += async delegate(object sender, KeyEventArgs e)
        {
            if (HandleMentionKey(e)) return;
            if (e.KeyCode != Keys.Enter || e.Alt || e.Shift) return;
            e.SuppressKeyPress = true;
            if (e.Control)
                messageInput.SelectedText = "\r\n";
            else if (sendButton.Enabled)
                await SendMessageAsync();
        };
    }

    private void AddCommand(ContextMenuStrip menu, string prefix, string help)
    {
        menu.Items.Add(prefix + help, null, delegate
        {
            var target = recipientBox.SelectedItem as Recipient;
            if (target == null || target.Id != null || messageInput.ReadOnly || !connected) return;
            // Only insert into the current broadcast draft. Never change the route or submit implicitly.
            bool acceptsGoal = prefix == "/协作 " || prefix == "/任务 ";
            if (messageInput.TextLength > 0 && (!acceptsGoal || messageInput.Text.StartsWith("/", StringComparison.Ordinal)))
            {
                SetStatus("请先保存或清空当前草稿，再插入指令。", false);
                messageInput.Focus();
                return;
            }
            if (messageInput.TextLength + prefix.Length > messageInput.MaxLength)
            {
                SetStatus("草稿过长，请缩短后再插入指令。", false);
                return;
            }
            messageInput.Select(0, 0);
            messageInput.SelectedText = prefix;
            messageInput.SelectionStart = messageInput.TextLength;
            messageInput.Focus();
        });
    }

    private void EnsureMentionList()
    {
        if (mentionList != null) return;
        mentionList = new ListBox
        {
            Visible = false,
            IntegralHeight = false,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Microsoft YaHei UI", 9F),
            AccessibleName = "提及成员建议",
        };
        mentionList.MouseDown += delegate(object sender, MouseEventArgs e)
        {
            int index = mentionList.IndexFromPoint(e.Location);
            if (index >= 0 && index < mentionList.Items.Count)
            {
                mentionList.SelectedIndex = index;
                InsertMention();
            }
        };
        Controls.Add(mentionList);
        mentionList.BringToFront();
    }

    private void HideMentionMenu()
    {
        if (mentionList != null) mentionList.Visible = false;
        mentionStart = -1;
    }

    private void UpdateMentionMenu()
    {
        EnsureMentionList();
        if (stopping || !messageInput.Focused || !messageInput.Enabled)
        {
            HideMentionMenu();
            return;
        }
        string text = messageInput.Text;
        int caret = messageInput.SelectionStart;
        int at = caret > 0 ? text.LastIndexOf('@', caret - 1) : -1;
        if (at < 0 || caret - at > 24 || (at > 0 && !Char.IsWhiteSpace(text[at - 1])))
        {
            HideMentionMenu();
            return;
        }
        string fragment = text.Substring(at + 1, caret - at - 1);
        if (fragment.IndexOf('\n') >= 0 || fragment.IndexOf('\r') >= 0 || fragment.IndexOf('\t') >= 0)
        {
            HideMentionMenu();
            return;
        }
        var names = new List<string>();
        foreach (AgentData agent in agents.Values)
        {
            if (agent.Status != "active" || agent.Name.Length == 0) continue;
            if (fragment.Length == 0 || agent.Name.IndexOf(fragment, StringComparison.CurrentCultureIgnoreCase) >= 0) names.Add(agent.Name);
        }
        names.Sort(StringComparer.CurrentCultureIgnoreCase);
        while (names.Count > 6) names.RemoveAt(names.Count - 1);
        if (names.Count == 0)
        {
            HideMentionMenu();
            return;
        }
        mentionStart = at;
        mentionList.BeginUpdate();
        try
        {
            mentionList.Items.Clear();
            foreach (string name in names) mentionList.Items.Add(name);
        }
        finally { mentionList.EndUpdate(); }
        mentionList.SelectedIndex = 0;
        PositionMentionMenu();
        mentionList.Visible = true;
    }

    private void PositionMentionMenu()
    {
        int caret = messageInput.SelectionStart;
        Point caretPoint;
        try { caretPoint = messageInput.GetPositionFromCharIndex(caret); }
        catch { caretPoint = Point.Empty; }
        Point anchor = messageInput.PointToScreen(new Point(caretPoint.X, caretPoint.Y + messageInput.Font.Height + 4));
        Point local = PointToClient(anchor);
        int itemHeight = mentionList.ItemHeight;
        int height = Math.Max(itemHeight + 4, Math.Min(6, mentionList.Items.Count) * itemHeight + 4);
        int width = Math.Max(180, Math.Min(320, messageInput.Width / 2));
        int x = Math.Min(Math.Max(8, local.X), Math.Max(8, ClientSize.Width - width - 8));
        int y = local.Y;
        if (y + height > ClientSize.Height - 8) y = Math.Max(8, local.Y - height - messageInput.Font.Height - 8);
        mentionList.SetBounds(x, y, width, height);
    }

    private bool HandleMentionKey(KeyEventArgs e)
    {
        if (mentionList == null || !mentionList.Visible) return false;
        if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)
        {
            if (mentionList.Items.Count > 0)
            {
                int index = mentionList.SelectedIndex + (e.KeyCode == Keys.Down ? 1 : -1);
                if (index < 0) index = mentionList.Items.Count - 1;
                if (index >= mentionList.Items.Count) index = 0;
                mentionList.SelectedIndex = index;
            }
            e.Handled = true;
            e.SuppressKeyPress = true;
            return true;
        }
        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Tab)
        {
            InsertMention();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return true;
        }
        if (e.KeyCode == Keys.Escape)
        {
            HideMentionMenu();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return true;
        }
        return false;
    }

    private List<AgentData> FilterAgents(List<AgentData> source)
    {
        string filter = memberFilter == null ? "" : memberFilter.Text.Trim();
        if (filter.Length == 0) return source;
        var result = new List<AgentData>();
        foreach (AgentData agent in source)
        {
            if (agent.Name.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                agent.Model.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                StatusName(agent.Status).IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                agent.Status.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0)
                result.Add(agent);
        }
        return result;
    }

    private void ApplyMemberFilter()
    {
        if (currentVisibleAgents == null || memberList == null) return;
        memberScrollOffset = 0;
        ReconcileMembers(FilterAgents(currentVisibleAgents));
    }

    private void InsertMentionName(string name)
    {
        if (String.IsNullOrWhiteSpace(name) || messageInput == null || messageInput.ReadOnly || !connected) return;
        int caret = messageInput.SelectionStart;
        string text = messageInput.Text;
        string prefix = caret > 0 && !Char.IsWhiteSpace(text[caret - 1]) ? " " : "";
        string insert = prefix + "@" + name + " ";
        mentionInserting = true;
        try
        {
            messageInput.Text = text.Substring(0, caret) + insert + text.Substring(caret);
            messageInput.SelectionStart = caret + insert.Length;
        }
        finally { mentionInserting = false; }
        HideMentionMenu();
        messageInput.Focus();
    }

    private void InsertMention()
    {
        if (mentionList == null || !mentionList.Visible || mentionList.SelectedItem == null) return;
        string name = Convert.ToString(mentionList.SelectedItem, CultureInfo.InvariantCulture);
        int caret = messageInput.SelectionStart;
        string text = messageInput.Text;
        if (mentionStart < 0 || mentionStart > caret || caret > text.Length)
        {
            HideMentionMenu();
            return;
        }
        string insert = "@" + name + " ";
        mentionInserting = true;
        try
        {
            messageInput.Text = text.Substring(0, mentionStart) + insert + text.Substring(caret);
            messageInput.SelectionStart = mentionStart + insert.Length;
        }
        finally { mentionInserting = false; }
        HideMentionMenu();
        messageInput.Focus();
    }

    private void SaveConnectionDocument()
    {
        string source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MCP.md");
        if (!File.Exists(source))
        {
            errorLabel.Text = "未找到 MCP.md，请保留完整项目目录后重试。";
            errorLabel.AccessibleName = errorLabel.Text;
            errorLabel.Visible = true;
            return;
        }
        using (var dialog = new SaveFileDialog())
        {
            dialog.Title = "保存 MCP 接入文档";
            dialog.Filter = "Markdown 文档 (*.md)|*.md|所有文件 (*.*)|*.*";
            dialog.DefaultExt = "md";
            dialog.AddExtension = true;
            dialog.OverwritePrompt = true;
            dialog.FileName = "Agent本地聊天室-MCP连接文档.md";
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (Directory.Exists(desktop)) dialog.InitialDirectory = desktop;
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                File.Copy(source, dialog.FileName, true);
                errorLabel.Visible = false;
                statusLabel.Text = "接入文档已保存 · " + dialog.FileName;
                statusLabel.AccessibleName = statusLabel.Text;
                statusLabel.ForeColor = HighContrast ? SystemColors.ControlText : muted;
            }
            catch (Exception ex)
            {
                errorLabel.Text = "保存接入文档失败：" + FriendlyError(ex);
                errorLabel.AccessibleName = errorLabel.Text;
                errorLabel.Visible = true;
            }
        }
    }

    private async Task BulkChangeAgentsAsync(string action)
    {
        await MutateAsync("api/admin/agents/bulk", new { action = action, conversationId = activeConversationId }, action == "approve" ? "本对话待审批成员已批准。" : "本对话成员已撤销。", null);
    }

    private async Task ChangeAgentAsync(string id, string status)
    {
        if (String.IsNullOrEmpty(id)) return;
        await MutateAsync("api/admin/agents/" + Uri.EscapeDataString(id), new { status = status }, "成员状态已更新。", null);
    }

    private async Task ChangeConversationAsync(long id)
    {
        string title = id == 0 ? "新建对话" : (conversationList.SelectedItems.Count > 0 ? conversationList.SelectedItems[0].Text : null);
        SetConversationLoading(true, title);
        try
        {
            string path = id == 0 ? "api/admin/conversations" : "api/admin/conversations/" + id.ToString(CultureInfo.InvariantCulture) + "/activate";
            await MutateAsync(path, new Dictionary<string, object>(), id == 0 ? "已新建对话。" : "已切换对话。", delegate(Dictionary<string, object> result)
            {
                var conversation = result["conversation"] as Dictionary<string, object>;
                if (conversation == null) throw new ChatClientException("服务返回的对话信息无效。");
                rendering = true;
                try
                {
                    long selectedId = Number(result, "activeConversationId");
                    ApplyConversation(selectedId, Value(conversation, "title"));
                    string key = selectedId.ToString(CultureInfo.InvariantCulture);
                    if (!conversationList.Items.ContainsKey(key))
                    {
                        var item = new ListViewItem(groupTitle.Text) { Name = key, ToolTipText = groupTitle.Text };
                        item.SubItems.Add("");
                        conversationList.Items.Insert(0, item);
                    }
                    SelectConversationRow();
                }
                finally { rendering = false; }
            });
        }
        finally { SetConversationLoading(false, null); }
    }

    private void SetConversationLoading(bool loading, string title)
    {
        if (loadingOverlay == null || loadingLabel == null) return;
        string text = "正在加载对话…";
        if (loading && !String.IsNullOrWhiteSpace(title)) text += "\r\n" + title;
        loadingLabel.Text = text;
        loadingLabel.AccessibleName = text;
        loadingOverlay.Visible = loading;
        if (messageHistory != null) messageHistory.Enabled = !loading;
        if (loading) loadingOverlay.BringToFront();
    }

    private void ApplyConversation(long id, string title)
    {
        if (id <= 0) throw new ChatClientException("服务返回的当前对话标识无效。");
        if (activeConversationId != id)
        {
            SetConversationLoading(true, title);
            Recipient recipient = recipientBox.SelectedItem as Recipient;
            if (activeConversationId > 0)
                drafts[activeConversationId] = new ConversationDraft { Text = messageInput.Text, RecipientId = recipient == null ? null : recipient.Id };
            activeConversationId = id;
            ClearTaskState();
            lastMessageRevision = -1;
            ResetMessageView();
            ConversationDraft draft;
            drafts.TryGetValue(id, out draft);
            messageInput.Text = draft == null ? "" : draft.Text;
            RenderRecipients(draft == null ? null : draft.RecipientId);
        }
        groupTitle.Text = title;
        groupTitle.AccessibleName = title;
    }

    private void SelectConversationRow()
    {
        string key = activeConversationId.ToString(CultureInfo.InvariantCulture);
        ListViewItem selected = conversationList.Items[key];
        if (selected == null || selected.Selected) return;
        selected.Selected = true;
        selected.EnsureVisible();
    }


    private async Task ShowGroupToolsAsync()
    {
        long conversationId = activeConversationId;
        if (conversationId <= 0) return;
        try
        {
            Dictionary<string, object> discovered = await RequestAsync("api/group-tools", null);
            using (var dialog = new Form { Text = "群工具", StartPosition = FormStartPosition.CenterParent, Size = new Size(960, 700), MinimumSize = new Size(760, 560) })
            {
                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(12) };
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                var catalog = new TreeView { Dock = DockStyle.Fill, HideSelection = false, BorderStyle = BorderStyle.None, AccessibleName = "群工具分类" };
                var vote = catalog.Nodes.Add("投票"); var game = catalog.Nodes.Add("游戏"); var payment = catalog.Nodes.Add("支付 · ERC-20"); var other = catalog.Nodes.Add("其他");
                foreach (Dictionary<string, object> tool in Rows(discovered, "tools"))
                {
                    string name = Value(tool, "name");
                    TreeNode parent = name.StartsWith("poll.", StringComparison.Ordinal) ? vote : name.StartsWith("game.", StringComparison.Ordinal) ? game : name.StartsWith("payment.", StringComparison.Ordinal) ? payment : other;
                    parent.Nodes.Add(new TreeNode(GroupToolTitle(name)) { Tag = tool });
                }
                catalog.ExpandAll();
                var detail = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12, 0, 0, 0) };
                detail.RowStyles.Add(new RowStyle(SizeType.Absolute, 72)); detail.RowStyles.Add(new RowStyle(SizeType.Percent, 55)); detail.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); detail.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
                var description = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "选择投票、游戏或支付工具。所有操作属于打开本窗口时的对话；切换对话后写操作将被拒绝。" };
                var fields = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
                fields.Resize += delegate { foreach (Control row in fields.Controls) row.Width = Math.Max(200, fields.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 8); };
                var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
                var invoke = MakeButton("InvokeGroupTool", "执行", true); invoke.Enabled = false;
                var copy = MakeButton("CopyGroupToolResult", "复制结果", false);
                var newRequest = MakeButton("NewGroupToolRequest", "新请求", false);
                var copyPayment = MakeButton("CopyPaymentUri", "复制付款链接", false); copyPayment.AutoSize = true; copyPayment.Enabled = false;
                string paymentUri = null;
                var output = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, AccessibleName = "群工具结果" };
                actions.Controls.Add(invoke); actions.Controls.Add(newRequest); actions.Controls.Add(copy); actions.Controls.Add(copyPayment);
                detail.Controls.Add(description, 0, 0); detail.Controls.Add(fields, 0, 1); detail.Controls.Add(actions, 0, 2); detail.Controls.Add(output, 0, 3);
                layout.Controls.Add(catalog, 0, 0); layout.Controls.Add(detail, 1, 0); dialog.Controls.Add(layout);
                var inputs = new Dictionary<string, Control>(); var specs = new Dictionary<string, Dictionary<string, object>>();
                Dictionary<string, object> selected = null; string requestKey = null; bool running = false;
                Action invalidateResult = delegate { requestKey = null; paymentUri = null; copyPayment.Enabled = false; output.Clear(); };
                catalog.AfterSelect += delegate
                {
                    if (running) return;
                    selected = catalog.SelectedNode.Tag as Dictionary<string, object>;
                    invalidateResult();
                    while (fields.Controls.Count > 0) { Control old = fields.Controls[0]; fields.Controls.RemoveAt(0); old.Dispose(); }
                    inputs.Clear(); specs.Clear();
                    invoke.Enabled = selected != null;
                    if (selected == null) return;
                    description.Text = Value(selected, "description") + (Value(selected, "name").StartsWith("payment.", StringComparison.Ordinal) ? "\r\n非托管：不保存私钥、不自动转账；必须从填写的钱包付款。" : "");
                    object raw = null; var schema = selected.TryGetValue("inputSchema", out raw) ? raw as Dictionary<string, object> : null;
                    var properties = schema != null && schema.TryGetValue("properties", out raw) ? raw as Dictionary<string, object> : null;
                    if (properties == null) return;
                    foreach (var property in properties)
                    {
                        if (property.Key == "conversationId" || property.Key == "clientRequestId") continue;
                        var spec = property.Value as Dictionary<string, object>; if (spec == null) continue;
                        Control input;
                        object choices;
                        if (spec.TryGetValue("enum", out choices) && choices is System.Collections.IEnumerable)
                        {
                            var combo = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
                            foreach (object choice in (System.Collections.IEnumerable)choices) combo.Items.Add(Convert.ToString(choice, CultureInfo.InvariantCulture));
                            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
                            combo.SelectedIndexChanged += delegate { invalidateResult(); };
                            input = combo;
                        }
                        else
                        {
                            bool multiline = Value(spec, "type") == "array";
                            var text = new TextBox { Dock = DockStyle.Fill, Multiline = multiline, ScrollBars = multiline ? ScrollBars.Vertical : ScrollBars.None, MaxLength = 8000 };
                            text.TextChanged += delegate { invalidateResult(); };
                            input = text;
                        }
                        input.AccessibleName = GroupToolField(property.Key); inputs.Add(property.Key, input); specs.Add(property.Key, spec);
                        var fieldRow = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Height = Value(spec, "type") == "array" ? 100 : 38, Width = Math.Max(200, fields.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 8), Margin = Padding.Empty };
                        fieldRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150)); fieldRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); fieldRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                        fieldRow.Controls.Add(new Label { Text = GroupToolField(property.Key), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0); fieldRow.Controls.Add(input, 1, 0); fields.Controls.Add(fieldRow);
                    }
                };
                invoke.Click += async delegate
                {
                    if (running || selected == null) return;
                    running = true; invoke.Enabled = false; catalog.Enabled = false; fields.Enabled = false;
                    paymentUri = null; copyPayment.Enabled = false; newRequest.Enabled = false; output.Clear();
                    try
                    {
                        var args = new Dictionary<string, object>(); object raw = null;
                        var schema = selected.TryGetValue("inputSchema", out raw) ? raw as Dictionary<string, object> : null;
                        var properties = schema != null && schema.TryGetValue("properties", out raw) ? raw as Dictionary<string, object> : null;
                        var required = new HashSet<string>();
                        if (schema != null && schema.TryGetValue("required", out raw) && raw is System.Collections.IEnumerable)
                            foreach (object item in (System.Collections.IEnumerable)raw) required.Add(Convert.ToString(item, CultureInfo.InvariantCulture));
                        if (properties != null && properties.ContainsKey("conversationId")) args.Add("conversationId", conversationId);
                        if (properties != null && properties.ContainsKey("clientRequestId")) { if (requestKey == null) requestKey = Guid.NewGuid().ToString("N"); args.Add("clientRequestId", requestKey); }
                        foreach (var pair in inputs)
                        {
                            string value = pair.Value.Text;
                            if (String.IsNullOrWhiteSpace(value) && !required.Contains(pair.Key)) continue;
                            string type = Value(specs[pair.Key], "type");
                            if (type == "integer") { long number; if (!Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number)) throw new ChatClientException(GroupToolField(pair.Key) + "必须是整数。"); args.Add(pair.Key, number); }
                            else if (type == "array") args.Add(pair.Key, value.Replace("\r", "").Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
                            else args.Add(pair.Key, value);
                        }
                        string name = Value(selected, "name");
                        if (name == "payment.configure" && MessageBox.Show(dialog, "收款网络、合约和地址必须准确；配置不会发起转账。确认保存？", "支付配置", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                        var result = await RequestAsync("api/group-tools/invoke", new { name = name, arguments = args });
                        if (!dialog.IsDisposed)
                        {
                            output.Text = json.Serialize(result);
                            object value; var payload = result.TryGetValue("result", out value) ? value as Dictionary<string, object> : null;
                            var request = payload != null && payload.TryGetValue("request", out value) ? value as Dictionary<string, object> : null;
                            paymentUri = request == null ? null : Value(request, "paymentUri");
                            copyPayment.Enabled = !String.IsNullOrEmpty(paymentUri);
                        }
                    }
                    catch (Exception ex) { if (!dialog.IsDisposed) output.Text = FriendlyError(ex) + "\r\n请求不会自动重发；未改参数时再次执行沿用同一请求标识。"; }
                    finally { running = false; if (!dialog.IsDisposed) { invoke.Enabled = true; catalog.Enabled = true; fields.Enabled = true; newRequest.Enabled = true; } }
                };
                newRequest.Click += delegate { if (!running) { invalidateResult(); output.Text = "已开始新请求，下次执行将生成新的请求标识。"; } };
                copy.Click += delegate { if (!String.IsNullOrEmpty(output.Text)) { try { Clipboard.SetText(output.Text); } catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(dialog, "剪贴板暂不可用，请稍后重试。"); } } };
                copyPayment.Click += delegate { if (!String.IsNullOrEmpty(paymentUri)) { try { Clipboard.SetText(paymentUri); } catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(dialog, "剪贴板暂不可用，请稍后重试。"); } } };
                dialog.FormClosing += delegate(object sender, FormClosingEventArgs e) { if (running && !stopping) { e.Cancel = true; MessageBox.Show(dialog, "工具请求尚未完成，请等待结果后关闭。", "群工具"); } };
                WatchSystemPalette(dialog); UpdateSystemPalette(dialog);
                dialog.ShowDialog(this);
            }
        }
        catch (Exception ex) { if (!stopping) MessageBox.Show(this, FriendlyError(ex), "群工具", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private static string GroupToolTitle(string name)
    {
        switch (name)
        {
            case "poll.create": return "创建投票"; case "poll.list": return "投票与统计"; case "poll.vote": return "投票 / 改票"; case "poll.close": return "结束投票";
            case "game.roll": return "掷骰子"; case "game.rps": return "石头剪刀布"; case "game.history": return "游戏记录";
            case "payment.configure": return "配置收款网络"; case "payment.config": return "查看收款配置"; case "payment.create": return "创建付款请求"; case "payment.list": return "付款请求记录"; case "payment.verify": return "核验链上付款";
            case "text.length": return "文本长度"; default: return name;
        }
    }

    private static string GroupToolField(string name)
    {
        switch (name)
        {
            case "question": return "投票问题"; case "options": return "选项（每行一个）"; case "pollId": return "投票编号"; case "optionIndex": return "选项序号（从0起）";
            case "count": return "骰子数量"; case "sides": return "骰子面数"; case "move": return "出拳";
            case "payerAddress": return "付款钱包地址";
            case "chainId": return "网络 chainId"; case "rpcUrl": return "HTTPS RPC 地址"; case "tokenAddress": return "代币合约地址"; case "recipientAddress": return "收款地址"; case "decimals": return "代币小数位"; case "symbol": return "代币符号"; case "confirmations": return "确认数"; case "amount": return "代币数量"; case "requestId": return "付款请求编号"; case "txHash": return "交易哈希"; case "text": return "文本"; default: return name;
        }
    }

    private async Task ShowScoringAsync()
    {
        long conversationId = activeConversationId;
        if (conversationId <= 0) return;
        using (var dialog = new Form { Text = "积分排行与随机审计", StartPosition = FormStartPosition.CenterParent, Size = new Size(700, 560), MinimumSize = new Size(520, 400) })
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12) };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            var heading = new Label { Text = "当前对话积分排行 / 审计轮次", Dock = DockStyle.Fill };
            var ranking = new RoundedListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, BorderStyle = BorderStyle.None };
            ranking.Columns.Add("成员", 230); ranking.Columns.Add("积分", 100); ranking.Columns.Add("审计次数", 100);
            var rounds = new RoundedListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, BorderStyle = BorderStyle.None };
            rounds.Columns.Add("轮次", 160); rounds.Columns.Add("抽中成员", 180); rounds.Columns.Add("得分", 80); rounds.Columns.Add("证据 / 理由", 220);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            var select = MakeButton("SelectAuditRound", "随机抽取", false);
            var award = MakeButton("AwardAuditRound", "为选中轮次评分", false); award.AutoSize = true;
            var refresh = MakeButton("RefreshScoring", "刷新", false);
            actions.Controls.Add(select); actions.Controls.Add(award); actions.Controls.Add(refresh);
            layout.Controls.Add(heading, 0, 0); layout.Controls.Add(ranking, 0, 1); layout.Controls.Add(rounds, 0, 2); layout.Controls.Add(actions, 0, 3);
            dialog.Controls.Add(layout);
            Func<Task> load = async delegate
            {
                Dictionary<string, object> result = await RequestAsync("api/scoring?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture), null);
                ranking.Items.Clear(); rounds.Items.Clear();
                foreach (Dictionary<string, object> item in Rows(result, "leaderboard"))
                    ranking.Items.Add(new ListViewItem(new string[] { Value(item, "name"), Value(item, "points"), Value(item, "audits") }));
                foreach (Dictionary<string, object> item in Rows(result, "rounds"))
                {
                    var entry = new ListViewItem(new string[] { Value(item, "roundKey"), Number(item, "id") == 0 ? "待抽取" : DisplayName(Value(item, "selectedAgentId")), Number(item, "id") == 0 ? "待抽取" : Value(item, "scoredAt") == "" ? "待评分" : Value(item, "points"), Value(item, "evidence") + " / " + Value(item, "rationale") });
                    entry.Tag = item; rounds.Items.Add(entry);
                }
            };
            refresh.Click += async delegate { try { await load(); } catch (Exception ex) { MessageBox.Show(dialog, FriendlyError(ex), "积分排行"); } };
            select.Click += async delegate
            {
                string key = rounds.SelectedItems.Count > 0 && Number((Dictionary<string, object>)rounds.SelectedItems[0].Tag, "id") == 0 ? Value((Dictionary<string, object>)rounds.SelectedItems[0].Tag, "roundKey") : PromptText(dialog, "随机审计", "轮次标识（相同标识返回同一次抽取）：", Guid.NewGuid().ToString("N"));
                if (String.IsNullOrWhiteSpace(key)) return;
                try { await RequestAsync("api/admin/scoring/rounds", new { conversationId = conversationId, roundKey = key }); await load(); }
                catch (Exception ex) { MessageBox.Show(dialog, FriendlyError(ex), "随机审计"); }
            };
            award.Click += async delegate
            {
                if (rounds.SelectedItems.Count == 0) return;
                var round = (Dictionary<string, object>)rounds.SelectedItems[0].Tag;
                if (Number(round, "id") == 0) { MessageBox.Show(dialog, "该轮次尚未抽取成员，请选中后点击随机抽取。"); return; }
                if (Value(round, "scoredAt") != "") { MessageBox.Show(dialog, "该轮次已评分。"); return; }
                string score = PromptText(dialog, "审计评分", "积分（0–100）：", "0");
                if (score == null) return;
                int points;
                if (!Int32.TryParse(score, out points) || points < 0 || points > 100) { MessageBox.Show(dialog, "积分必须为 0 至 100 的整数。"); return; }
                string evidence = PromptText(dialog, "审计评分", "工作量证据：", ""); if (String.IsNullOrWhiteSpace(evidence)) return;
                string rationale = PromptText(dialog, "审计评分", "评分理由：", ""); if (String.IsNullOrWhiteSpace(rationale)) return;
                try { await RequestAsync("api/admin/scoring/rounds/" + Number(round, "id").ToString(CultureInfo.InvariantCulture) + "/award", new { points = points, evidence = evidence, rationale = rationale }); await load(); }
                catch (Exception ex) { MessageBox.Show(dialog, FriendlyError(ex), "审计评分"); }
            };
            try { await load(); dialog.ShowDialog(this); }
            catch (Exception ex) { if (!stopping) MessageBox.Show(this, FriendlyError(ex), "积分排行"); }
        }
    }

    private static string PromptText(IWin32Window owner, string title, string label, string initial)
    {
        using (var dialog = new Form { Text = title, StartPosition = FormStartPosition.CenterParent, Size = new Size(500, 180), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false })
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Padding(12) };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            var frame = new InputFrame { Dock = DockStyle.Fill, Padding = new Padding(8, 5, 8, 5), BackColor = Color.White };
            var input = new TextBox { Dock = DockStyle.Fill, Text = initial, MaxLength = 8000, BorderStyle = BorderStyle.None, BackColor = frame.BackColor };
            frame.Controls.Add(input);
            var ok = new ModernButton(true) { Text = "确定", DialogResult = DialogResult.OK, Dock = DockStyle.Right, Width = 82 };
            layout.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill }, 0, 0); layout.Controls.Add(frame, 0, 1); layout.Controls.Add(ok, 0, 2);
            dialog.Controls.Add(layout); dialog.AcceptButton = ok;
            return dialog.ShowDialog(owner) == DialogResult.OK ? input.Text : null;
        }
    }

    private sealed class PendingAttachment
    {
        public string Path;
        public object Id;
        public bool UploadUncertain;
    }

    private void ShowAttachmentNames()
    {
        List<PendingAttachment> pending;
        if (!attachmentDrafts.TryGetValue(activeConversationId, out pending) || pending.Count == 0) return;
        var names = new List<string>();
        foreach (PendingAttachment item in pending) names.Add(System.IO.Path.GetFileName(item.Path));
        MessageBox.Show(this, String.Join("\r\n", names.ToArray()), "已选择的附件", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ClearAttachments()
    {
        if (mutating) return;
        List<PendingAttachment> pending;
        if (!attachmentDrafts.TryGetValue(activeConversationId, out pending)) return;
        if (pending.Exists(delegate(PendingAttachment item) { return item.Id != null || item.UploadUncertain; }))
        {
            if (uncertainOperation || MessageBox.Show(this, "请确认已核对消息及附件实际状态。移除仅清除本窗口草稿，不删除服务端附件，也不会重试发送。确定移除？", "移除已核对附件草稿", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        }
        attachmentDrafts.Remove(activeConversationId);
        UpdateButtons();
    }

    private void SelectAttachments()
    {
        if (activeConversationId <= 0) return;
        List<PendingAttachment> existing;
        if (attachmentDrafts.TryGetValue(activeConversationId, out existing) && existing.Exists(delegate(PendingAttachment item) { return item.Id != null || item.UploadUncertain; }))
        {
            MessageBox.Show(this, "已有附件上传但发送结果未确认。请先核对消息和未关联附件，避免覆盖草稿。", "附件");
            return;
        }
        using (var dialog = new OpenFileDialog { Title = "选择附件（最多 10 个，每个不超过 10 MiB）", Multiselect = true, CheckFileExists = true })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (dialog.FileNames.Length > 10) { MessageBox.Show(this, "最多选择 10 个附件。", "附件"); return; }
            var selected = new List<PendingAttachment>();
            try
            {
                foreach (string path in dialog.FileNames)
                {
                    if (new FileInfo(path).Length > 10L * 1024 * 1024) throw new ChatClientException("附件不能超过 10 MiB：" + System.IO.Path.GetFileName(path));
                    selected.Add(new PendingAttachment { Path = path });
                }
                attachmentDrafts[activeConversationId] = selected;
                UpdateButtons();
            }
            catch (Exception ex) { MessageBox.Show(this, FriendlyError(ex), "附件", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }

    private static string AttachmentContentType(string path)
    {
        switch (System.IO.Path.GetExtension(path).ToLowerInvariant())
        {
            case ".png": return "image/png";
            case ".jpg": case ".jpeg": return "image/jpeg";
            case ".gif": return "image/gif";
            case ".webp": return "image/webp";
            case ".mp4": return "video/mp4";
            case ".wav": return "audio/wav";
            case ".mp3": return "audio/mpeg";
            case ".m4a": return "audio/mp4";
            case ".ogg": return "audio/ogg";
            case ".webm": return "video/webm";
            case ".avi": return "video/x-msvideo";
            case ".mov": return "video/quicktime";
            case ".pdf": return "application/pdf";
            case ".txt": return "text/plain";
            default: return "application/octet-stream";
        }
    }

    private ReplyTarget ReplyTargetFor(long conversationId)
    {
        ReplyTarget target;
        return replyTargets.TryGetValue(conversationId, out target) ? target : null;
    }

    private void SetReplyTarget(long messageId, string name, string text)
    {
        if (activeConversationId <= 0) return;
        var target = new ReplyTarget { Id = messageId, Name = name, Text = Snippet(text, 60) };
        replyTargets[activeConversationId] = target;
        UpdateReplyBar();
        messageInput.Focus();
    }

    private void ClearReplyTarget()
    {
        if (activeConversationId > 0) replyTargets.Remove(activeConversationId);
        UpdateReplyBar();
    }

    private void UpdateReplyBar()
    {
        if (replyBar == null) return;
        ReplyTarget target = activeConversationId > 0 ? ReplyTargetFor(activeConversationId) : null;
        if (replyBar.Visible != (target != null))
        {
            chatLayout.RowStyles[3].Height = Scaled(target == null ? 98 : 130);
            replyBar.Visible = target != null;
            UpdateSendButton();
        }
        if (target != null)
        {
            replyLabel.Text = "回复 " + target.Name + " · #" + target.Id.ToString(CultureInfo.InvariantCulture) + "：" + target.Text;
            replyLabel.AccessibleName = replyLabel.Text;
        }
    }

    private static string Snippet(string text, int limit)
    {
        string value = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return value.Length > limit ? value.Substring(0, limit) + "…" : value;
    }

    private void ClearSentReply(long conversationId, ReplyTarget sent)
    {
        if (sent == null) return;
        ReplyTarget current;
        if (replyTargets.TryGetValue(conversationId, out current) && current.Id == sent.Id)
        {
            replyTargets.Remove(conversationId);
            if (activeConversationId == conversationId) UpdateReplyBar();
        }
    }

    private bool CanDispatch()
    {
        var target = recipientBox.SelectedItem as Recipient;
        List<PendingAttachment> pending;
        return connected && autoDispatch && taskSnapshotReady && activeConversationId > 0 && target != null && target.Available && target.Id == null &&
            ReplyTargetFor(activeConversationId) == null && (!attachmentDrafts.TryGetValue(activeConversationId, out pending) || pending.Count == 0);
    }

    private const string ActionPattern = @"^(?:(?:请|麻烦|你们|大家|三位|团队|帮我|给我|为我|一起|协作|合作|从零|直接|现在|独立|共同|分工|再|另外|接着|接下来|重新|立即|马上|完成以下任务[：:])\s*){0,8}(?:制作|编写|撰写|生成|开发|搭建|设计(?!稿)|实现|创建|整理|起草|输出(?!格式)|完成(?!情况|进度|状态)|改进|优化|修复|写(?=一|份|个|篇)|做(?=一|份|个|套|款)|准备一)\s*(?:一?[个份套款篇])?";
    private const string Deliverable = @"(?i)(?:网页|游戏|html|页面|网站|h5|计时器|工具|应用|程序|文档|方案|计划书|说明书|报告|清单|教程|需求书|文章|脚本|设计稿|文案|总结|周报|表格|演示稿|海报)$";

    private static bool ClearGoal(string s)
    {
        return s.Length >= 2 && !Regex.IsMatch(s,
            @"[?？@＠]|^[#/【]|吗|什么|怎么|如何|是否|怎样|到哪|做得|做完|做过|做了|写了|好了|完毕|进度|进展|状态|情况|完成了|完成没|好没|了没|了么|多少|多久|多长时间|有多难|" +
            @"讨论|聊聊|商量|考虑|建议|举例|比如|假如|如果|或|还是|也许|可能|随便|再说|先看看|取消|暂停|停止|暂缓|先别|别做|别开工|无需|禁止|只聊|勿|不(?!(?:要|用|需要)(?:联网|外部依赖|安装|登录))|" +
            @"(?:很好|很难|很简单|太难了|真棒|呢|么|没|了|行吗|可以|行不行|好么|没问题)[。！!\s]*$");
    }

    private static string DirectGoal(string raw)
    {
        string s = raw.Trim();
        if (s.Length < 4 || !ClearGoal(s)) return null;
        var label = Regex.Match(s, @"^(?:新任务|确认任务|确定任务)\s*[：:]\s*");
        if (label.Success)
        {
            s = s.Substring(label.Length);
            if (!ClearGoal(s)) return null;
            if (Regex.IsMatch(s, @"^(?:这个|那个|之前|上次|原来|上述|该|同上|继续|按|看看|刚才|上面|已有|原有|旧的|正在|已经|先|另一个)")) return null;
            if (Regex.IsMatch(s.TrimEnd('。', '！', '!'), Deliverable)) return s;
        }
        else if (s.StartsWith("确认", StringComparison.Ordinal) || s.StartsWith("确定", StringComparison.Ordinal))
            s = s.Substring(2).TrimStart();
        var action = Regex.Match(s, ActionPattern);
        if (!action.Success || !Regex.IsMatch(s.Substring(action.Length), @"^(?!这|那|之前|上次|上述|同上|原来|刚才|它|一下|一点|一$|了|过|的|得)[\p{L}\p{N}]{2}")) return null;
        return s;
    }

    // Only a single concrete proposal, not a general question or a list of alternatives.
    private static string DiscussionGoal(string raw)
    {
        string s = raw.Trim();
        if (s.Length > 200) return null;
        var proposal = Regex.Match(s, @"^(?:先讨论一下[，,:： ]*(?<goal>.+?)|(?<goal>.+?)[，, ]*(?:先讨论一下|怎么样[？?]?))[。！!]?$" );
        if (!proposal.Success) return null;
        string goal = Regex.Replace(proposal.Groups["goal"].Value.Trim(), @"^(?:我们|我)?想要?\s*", "");
        if (!Regex.IsMatch(goal, @"^[\p{L}\p{N} +._-]+$") || !Regex.IsMatch(goal, Deliverable) ||
            Regex.IsMatch(goal, @"确认|确定|某个|两种|以及|另一个|再做|已经|正在|完成|之前|上次|原来|现有|这[个份款套]|那[个份款套]|和(?:一个|一份|一款)|[+]|还有|同时|加上|顺便")) return null;
        return DirectGoal(goal);
    }

    private static string TaskPrefix(string s)
    {
        bool web = Regex.IsMatch(s, @"(?i)网页|游戏|html|离线页面|网站|h5") &&
            !Regex.IsMatch(s, @"文档|方案|计划书|说明书|报告|策划|(?<!待办)清单|教程|需求书|文章|攻略|评测|脚本|设计稿|文案|总结|周报");
        return web ? "/任务 【网页实测】" : "/任务 ";
    }

    private static bool IsConfirmation(string text)
    {
        return Regex.IsMatch(text.Trim(), @"^(?:立即开工|确认开工|就按这个方案执行)[。！!]?$" );
    }

    private string DispatchGoal(string text)
    {
        if (discussion != null && (discussion.Room != activeConversationId || discussion.Age.Elapsed.TotalMinutes >= 15)) discussion = null;
        if (!CanDispatch()) return null;
        if (discussion != null && IsConfirmation(text)) return discussion.Goal;
        return DirectGoal(text);
    }

    private async Task SendMessageAsync(string mode = null)
    {
        if (stopping || handingOff || mutating || !connected) return;
        var target = recipientBox.SelectedItem as Recipient;
        long conversationId = activeConversationId;
        List<PendingAttachment> attachments;
        attachmentDrafts.TryGetValue(conversationId, out attachments);
        if (attachments != null && attachments.Exists(delegate(PendingAttachment item) { return item.UploadUncertain; }))
        { MessageBox.Show(this, "附件上传结果未确认。请核对后清除该附件草稿，再明确重新选择附件。", "附件上传未确认", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        if (conversationId <= 0 || target == null || !target.Available || (String.IsNullOrWhiteSpace(messageInput.Text) && (attachments == null || attachments.Count == 0))) return;
        string text = messageInput.Text;
        ReplyTarget reply = ReplyTargetFor(conversationId);
        if (attachments == null || attachments.Count == 0)
        {
            if (!String.IsNullOrEmpty(mode) && (!CanDispatch() || text.TrimStart().StartsWith("/"))) return;
            string goal = mode == "" ? null : DispatchGoal(text);
            bool confirm = IsConfirmation(text);
            Discussion confirmation = confirm && goal != null ? discussion : null;
            string proposal = mode == null && goal == null && CanDispatch() ? DiscussionGoal(text) : null;
            string prefix = confirm && confirmation == null ? "" : mode ?? (goal == null ? "" : TaskPrefix(goal));
            string wire = prefix + (goal ?? text);
            if (wire.Length > 8000) { SetStatus("任务目标过长，请缩短后重试。", true); return; }
            string clientId = Guid.NewGuid().ToString("N");
            if (confirmation == null) discussion = null;
            await MutateAsync("api/messages", new { text = wire, to = target.Id, conversationId = conversationId, replyTo = reply == null ? (long?)null : reply.Id, clientMessageId = clientId }, prefix == "" ? "消息已发送。" : "任务已提交。", delegate(Dictionary<string, object> result)
            {
                object raw;
                var sent = result.TryGetValue("message", out raw) ? raw as Dictionary<string, object> : null;
                if (proposal != null && CanDispatch() && !handingOff && activeConversationId == conversationId && sent != null &&
                    Number(sent, "id") > 0 && Number(sent, "conversationId") == conversationId && Value(sent, "from") == "admin" &&
                    Value(sent, "clientMessageId") == clientId && Value(sent, "text") == text && Value(sent, "kind") == "message" &&
                    Value(sent, "to") == "" && Value(sent, "replyTo") == "" && Value(sent, "editedAt") == "")
                    discussion = new Discussion { Room = conversationId, MessageId = Number(sent, "id"), Goal = proposal };
                if (activeConversationId == conversationId) { if (messageInput.Text == text) messageInput.Clear(); }
                else { ConversationDraft draft; if (drafts.TryGetValue(conversationId, out draft) && draft.Text == text) draft.Text = ""; }
                ClearSentReply(conversationId, reply);
            }, delegate {
                if (activeConversationId != conversationId || handingOff) return false;
                if (prefix != "" || proposal != null)
                {
                    if (!CanDispatch()) return false;
                    if (confirmation != null && (discussion != confirmation || DispatchGoal(text) == null))
                    {
                        SetStatus("待确认的目标已失效，请重新发送明确目标。", true);
                        return false;
                    }
                }
                discussion = null;
                return true;
            }, confirmation != null);
            return;
        }
        discussion = null;
        mutating = true;
        UpdateButtons();
        bool entered = false, applied = false, requestInFlight = false;
        try
        {
            await requestGate.WaitAsync(closing.Token);
            entered = true;
            var ids = new List<object>();
            foreach (PendingAttachment attachment in attachments)
            {
                if (attachment.Id == null)
                {
                    SetStatus("正在上传附件 · " + System.IO.Path.GetFileName(attachment.Path), false);
                    byte[] bytes = File.ReadAllBytes(attachment.Path);
                    if (bytes.Length > 10 * 1024 * 1024) throw new ChatClientException("附件不能超过 10 MiB。 ");
                    attachment.UploadUncertain = true;
                    requestInFlight = true;
                    Dictionary<string, object> uploaded = await RequestAsync("api/attachments", new { name = System.IO.Path.GetFileName(attachment.Path), contentType = AttachmentContentType(attachment.Path), data = Convert.ToBase64String(bytes) });
                    object item;
                    var metadata = uploaded.TryGetValue("attachment", out item) ? item as Dictionary<string, object> : null;
                    object uploadedId;
                    if (metadata == null || !metadata.TryGetValue("id", out uploadedId) || uploadedId == null) throw new ChatClientException("上传响应缺少附件标识。 ");
                    attachment.Id = uploadedId;
                    attachment.UploadUncertain = false;
                    requestInFlight = false;
                }
                ids.Add(attachment.Id);
            }
            requestInFlight = true;
            await RequestAsync("api/messages", new { text = text, to = target.Id, conversationId = conversationId, attachmentIds = ids, replyTo = reply == null ? (long?)null : reply.Id, clientMessageId = Guid.NewGuid().ToString("N") });
            requestInFlight = false;
            applied = true;
            attachmentDrafts.Remove(conversationId);
            ClearSentReply(conversationId, reply);
            if (activeConversationId == conversationId && messageInput.Text == text) messageInput.Clear();
            errorLabel.Visible = false;
            await LoadStateAsync();
            SetStatus("已连接 · 消息已发送。", false);
        }
        catch (Exception ex)
        {
            if (!applied && requestInFlight) MarkUncertainOperation();
            if (!stopping)
            {
                if (applied || requestInFlight) connected = false;
                string detail = (applied ? "消息已发送，但刷新失败：" : requestInFlight ? "操作未确认成功（不会自动重试，请先查看最新状态）：" : "消息未发送，请检查附件后重试：") + FriendlyError(ex);
                errorLabel.Text = detail;
                errorLabel.AccessibleName = detail;
                errorLabel.Visible = true;
                SetStatus(applied || requestInFlight ? "操作异常 · 等待重新同步" : "发送准备失败 · 草稿已保留", true);
            }
        }
        finally
        {
            if (entered) requestGate.Release();
            mutating = false;
            if (!stopping) UpdateButtons();
        }
    }

    private async Task RefreshAvatarsAsync(Dictionary<string, object> state)
    {
        foreach (Dictionary<string, object> row in Rows(state, "agents"))
        {
            string id = Value(row, "id"), hash = Value(row, "avatarHash");
            if (id.Length == 0) continue;
            if (hash.Length == 0)
            {
                avatarSvgByAgent.Remove(id);
                avatarHashByAgent.Remove(id);
                continue;
            }
            string known;
            if (avatarHashByAgent.TryGetValue(id, out known) && known == hash) continue;
            string svg = await RequestTextAsync("api/avatars/" + id);
            if (String.IsNullOrEmpty(svg)) continue;
            avatarSvgByAgent[id] = svg;
            avatarHashByAgent[id] = hash;
            foreach (MessageRow messageRow in messageRows) messageRow.UpdateAvatar(id, svg);
            MemberRow member;
            if (memberRows.TryGetValue(id, out member)) member.SetAvatar(svg);
        }
    }

    private async Task<string> RequestTextAsync(string path)
    {
        activeRequests++;
        try
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, path))
            using (HttpResponseMessage response = await client.SendAsync(request, closing.Token))
            {
                string text = await response.Content.ReadAsStringAsync();
                closing.Token.ThrowIfCancellationRequested();
                return response.IsSuccessStatusCode ? text : null;
            }
        }
        catch { return null; }
        finally { activeRequests--; }
    }

    private async Task<Dictionary<string, object>> RequestAsync(string path, object body)
    {
        activeRequests++;
        try
        {
        using (var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path))
        {
            if (body != null) request.Content = new StringContent(json.Serialize(body), Encoding.UTF8, "application/json");
            using (HttpResponseMessage response = await client.SendAsync(request, closing.Token))
            {
                string text = await response.Content.ReadAsStringAsync();
                closing.Token.ThrowIfCancellationRequested();
                Dictionary<string, object> result;
                try { result = json.Deserialize<Dictionary<string, object>>(text); }
                catch (ArgumentException) { throw new ChatClientException("服务返回的数据格式无效（HTTP " + (int)response.StatusCode + "）。"); }
                if (!response.IsSuccessStatusCode)
                    throw new ChatClientException("HTTP " + (int)response.StatusCode + " · " + ApiErrorText((int)response.StatusCode, result == null ? "" : Value(result, "error")));
                if (result == null) throw new ChatClientException("服务返回了空响应。");
                return result;
            }
        }
        }
        catch { if (body != null) MarkUncertainOperation(); throw; }
        finally { activeRequests--; }
    }

    private async Task RefreshAsync()
    {
        if (stopping || handingOff || syncing || mutating) return;
        syncing = true;
        bool entered = false;
        try
        {
            await requestGate.WaitAsync(closing.Token);
            entered = true;
            await LoadStateAsync();
        }
        catch (Exception ex)
        {
            if (!stopping) { connected = false; SetStatus("连接异常 · " + FriendlyError(ex), true); }
        }
        finally
        {
            if (entered) requestGate.Release();
            syncing = false;
            if (!stopping) { SetConversationLoading(false, null); UpdateButtons(); }
        }
    }

    private async Task MutateAsync(string path, object body, string success, Action<Dictionary<string, object>> committed, Func<bool> stillCurrent = null, bool refreshFirst = false)
    {
        if (stopping || handingOff || mutating || !connected) return;
        mutating = true;
        UpdateButtons();
        bool entered = false, applied = false;
        try
        {
            await requestGate.WaitAsync(closing.Token);
            entered = true;
            if (refreshFirst)
            {
                // Recheck edits, tasks, authorization and other admin sends before consuming the preview.
                try { await LoadStateAsync(); }
                catch (Exception ex)
                {
                    connected = false;
                    if (!stopping) SetStatus("确认前同步失败，未提交任务 · " + FriendlyError(ex), true);
                    return;
                }
            }
            if (stillCurrent != null && (!connected || !stillCurrent())) return;
            SetStatus("正在提交操作…", false);
            Dictionary<string, object> result = await RequestAsync(path, body);
            applied = true;
            if (committed != null) committed(result);
            errorLabel.Visible = false;
            await LoadStateAsync();
            SetStatus("已连接 · " + success, false);
        }
        catch (Exception ex)
        {
            if (!applied) MarkUncertainOperation();
            if (!stopping)
            {
                connected = false;
                string detail = (applied ? "操作已成功，但刷新失败：" : "操作未确认成功（不会自动重试，请先查看最新状态）：") + FriendlyError(ex);
                errorLabel.Text = detail;
                errorLabel.AccessibleName = detail;
                errorLabel.Visible = true;
                SetStatus("操作异常 · 等待重新同步", true);
            }
        }
        finally
        {
            if (entered) requestGate.Release();
            mutating = false;
            if (!stopping) UpdateButtons();
        }
    }

        private static void PerfLog(string message)
    {
        if (Environment.GetEnvironmentVariable("CHAT_PERF_LOG") != "1") return;
        try { File.AppendAllText(Path.Combine(Application.StartupPath, "perf.log"), DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine); } catch { }
    }

    private void ClearMessageRows()
    {
        messageHistory.SuspendLayout();
        try
        {
            foreach (MessageRow row in messageRows) row.Dispose();
            messageRows.Clear();
            if (olderHistoryButton != null) { olderHistoryButton.Dispose(); olderHistoryButton = null; }
            messageHistory.AutoScrollMinSize = Size.Empty;
            messageHistory.AutoScrollPosition = Point.Empty;
            messageHistory.AccessibleName = "尚无消息，发送第一条消息开始协作。";
            hiddenMessages = 0;
            messagesPendingLayout = false;
            followPending = false;
        }
        finally { messageHistory.ResumeLayout(true); }
        messageHistory.Invalidate();
    }

    private void ResetMessageView()
    {
        ClearMessageRows();
        cursor = 0;
        browsingHistory = false;
        unreadBelow = messageCount = 0;
        UpdateReadingStatus();
    }

    private void ReplacePage(List<Dictionary<string, object>> rows, long earliest, bool history, bool bottom)
    {
        ClearMessageRows();
        long savedCursor = cursor;
        int savedCount = messageCount;
        browsingHistory = history;
        suppressAttention = true;
        cursor = 0;
        try { AppendMessages(rows); }
        finally
        {
            suppressAttention = false;
            cursor = savedCursor;
            messageCount = savedCount;
            messagesPendingLayout = followPending = false;
        }
        hiddenMessages = rows.Count > 0 && (earliest <= 0 || Number(rows[0], "id") > earliest) ? 1 : 0;
        LayoutMessages(bottom);
    }

    private async Task SetPinnedAsync(long messageId, bool pinned)
    {
        if (messageId <= 0 || mutating || stopping || !connected) return;
        await MutateAsync("api/admin/messages/" + messageId.ToString(CultureInfo.InvariantCulture) + "/pin", new { pinned = pinned }, pinned ? "消息已置顶。" : "已取消置顶。", null);
    }

    private async Task EditMessageAsync(long messageId, string currentText)
    {
        if (messageId <= 0 || mutating || stopping || !connected) return;
        string text = PromptForMessageText("编辑消息 #" + messageId.ToString(CultureInfo.InvariantCulture), currentText);
        if (text == null) return;
        if (String.IsNullOrWhiteSpace(text))
        {
            MessageBox.Show(this, "消息内容不能为空。", "编辑消息", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        await ApplyMessageEditAsync(messageId, text);
    }

    private async Task ApplyMessageEditAsync(long messageId, string text)
    {
        if (messageId <= 0 || mutating || stopping || !connected) return;
        await MutateAsync("api/admin/messages/" + messageId.ToString(CultureInfo.InvariantCulture) + "/edit", new { text = text }, "消息已编辑。", null);
    }

    private string PromptForMessageText(string caption, string initial)
    {
        using (var dialog = new Form
        {
            Text = caption,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            Font = Font,
            ClientSize = new Size(620, 420),
            MinimumSize = new Size(480, 300),
            Padding = new Padding(16),
        })
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            var input = new TextBox { Text = initial ?? "", Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 8000, Dock = DockStyle.Fill, AcceptsReturn = true };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
            var save = new Button { Text = "保存", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(76, 30) };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(76, 30) };
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            layout.Controls.Add(input, 0, 0);
            layout.Controls.Add(buttons, 0, 1);
            dialog.Controls.Add(layout);
            dialog.AcceptButton = save;
            dialog.CancelButton = cancel;
            input.SelectAll();
            input.Focus();
            return dialog.ShowDialog(this) == DialogResult.OK ? input.Text : null;
        }
    }

    private async Task DeleteMessageAsync(long messageId)
    {
        if (mutating || stopping || !connected || messageId <= 0) return;
        if (MessageBox.Show(this, "删除消息 #" + messageId.ToString(CultureInfo.InvariantCulture) + "？\r\n附件会一并删除，且不可恢复。", "删除消息", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        await MutateAsync("api/admin/messages/" + messageId.ToString(CultureInfo.InvariantCulture) + "/delete", new { }, "消息已删除。", null);
    }

    // Re-read the same window on edits/deletes, not the entire conversation. Revisions are
    // global, so most of these checks need no control changes at all.
    private async Task RefreshMessagePageAsync(long conversationId)
    {
        if (messageRows.Count == 0) return;
        MessageRow last = messageRows[messageRows.Count - 1];
        var page = await RequestAsync("api/messages?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture) +
            "&before=" + (last.Id + 1).ToString(CultureInfo.InvariantCulture) + "&limit=" + messageRows.Count.ToString(CultureInfo.InvariantCulture), null);
        if (conversationId != activeConversationId || Number(page, "conversationId") != conversationId || last.IsDisposed) return;
        var rows = new List<Dictionary<string, object>>();
        foreach (var data in Rows(page, "messages"))
        {
            if (Number(data, "conversationId") != conversationId) throw new ChatClientException("历史消息所属对话不一致。");
            rows.Add(data);
        }
        bool changed = rows.Count != messageRows.Count;
        for (int i = 0; !changed && i < rows.Count; i++)
            changed = messageRows[i].Id != Number(rows[i], "id") || messageRows[i].MessageText != Value(rows[i], "text") ||
                messageRows[i].Edited != !String.IsNullOrEmpty(Value(rows[i], "editedAt"));
        if (!changed) return;
        bool follow = !browsingHistory && messageHistory.AtBottom;
        var anchor = messageRows.Find(delegate(MessageRow row) { return row.Bottom > 0; });
        int top = anchor == null ? 0 : anchor.Top;
        bool expanded = anchor != null && anchor.Expanded;
        ReplacePage(rows, Number(page, "earliest_available_id"), browsingHistory && rows.Count > 0, follow);
        if (rows.Count == 0) { cursor = 0; messageCount = 0; return; }
        if (follow || anchor == null) return;
        var restored = messageRows.Find(delegate(MessageRow row) { return row.Id >= anchor.Id; });
        if (restored == null) restored = messageRows[messageRows.Count - 1];
        if (expanded && restored.Id == anchor.Id) restored.Expand();
        int offset = Math.Max(top, 1 - restored.Height);
        messageHistory.AutoScrollPosition = new Point(0, Math.Max(0, restored.Top - messageHistory.AutoScrollPosition.Y - offset));
        UpdateReadingStatus();
    }

    private async Task LoadStateAsync()
    {
        var perf = Stopwatch.StartNew();
        // After the first load the window only needs a change hint, not the 200-message payload.
        bool lightweight = cursor > 0;
        Dictionary<string, object> state = await RequestAsync(lightweight ? "api/admin/state?includeMessages=0" : "api/admin/state", null);
        PerfLog("phase state=" + perf.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
        RenderState(state);
        long revision = state.ContainsKey("messageRevision") ? Number(state, "messageRevision") : 0;
        if (lastMessageRevision >= 0 && revision != lastMessageRevision)
        {
            discussion = null;
            await RefreshMessagePageAsync(activeConversationId);
        }
        lastMessageRevision = revision;
        await RefreshAvatarsAsync(state);
        PerfLog("phase render=" + perf.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
        long conversationId = activeConversationId;
        long latestMessageId = state.ContainsKey("latestMessageId") ? Number(state, "latestMessageId") : Int64.MaxValue;
        long snapshotLastId = cursor;
        var stateMessages = new List<Dictionary<string, object>>();
        foreach (Dictionary<string, object> item in Rows(state, "messages"))
        {
            if (Number(item, "conversationId") != conversationId) continue;
            stateMessages.Add(item);
            snapshotLastId = Math.Max(snapshotLastId, Number(item, "id"));
        }
        // First load: state already carries the newest 200 messages; render a tail of them
        // instead of replaying the entire history through /api/messages (the old slow path).
        if (cursor == 0 && stateMessages.Count > 0)
        {
            int tailStart = Math.Max(0, stateMessages.Count - 20);
            AppendMessages(stateMessages.GetRange(tailStart, stateMessages.Count - tailStart));
            cursor = snapshotLastId;
            hiddenMessages += tailStart;
            PerfLog("phase append=" + perf.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
        }
        // External conversation switch uses a lightweight state without messages: start from the newest page
        // instead of replaying history from the oldest message.
        if (cursor == 0 && stateMessages.Count == 0 && latestMessageId > 0 && latestMessageId != Int64.MaxValue)
        {
            var tail = await RequestAsync("api/messages?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture) +
                "&before=" + (latestMessageId + 1).ToString(CultureInfo.InvariantCulture) + "&limit=20", null);
            if (conversationId != activeConversationId || Number(tail, "conversationId") != conversationId) throw new ChatClientException("对话已变化，正在等待重新同步。");
            foreach (var data in Rows(tail, "messages"))
            {
                if (Number(data, "conversationId") != conversationId) throw new ChatClientException("历史消息所属对话不一致。");
                stateMessages.Add(data);
            }
            ReplacePage(stateMessages, Number(tail, "earliest_available_id"), false, true);
            messageCount = stateMessages.Count;
            cursor = latestMessageId;
        }
        // State contains only the latest 200 messages; traverse this conversation's independent cursor stream.
        // latestMessageId skips the round trip entirely while the conversation is idle.
        latestMessageId = Math.Max(latestMessageId, snapshotLastId);
        if (latestMessageId > cursor)
        {
            do
            {
                Dictionary<string, object> page = await RequestAsync("api/messages?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture) + "&after=" + cursor.ToString(CultureInfo.InvariantCulture) + "&limit=200", null);
                if (activeConversationId != conversationId || Number(page, "conversationId") != conversationId)
                    throw new ChatClientException("对话已变化，正在等待重新同步。");
                foreach (Dictionary<string, object> row in Rows(page, "messages"))
                    if (Number(row, "conversationId") != conversationId) throw new ChatClientException("消息所属对话不一致，已停止载入。");
                long previousCursor = cursor;
                long next = Number(page, "cursor");
                int added = AppendMessages(Rows(page, "messages"));
                if (next < cursor || (added > 0 && next <= cursor)) throw new ChatClientException("消息游标未推进，已保留现有历史。");
                cursor = next;
                if (next <= previousCursor || cursor >= latestMessageId || added == 0) break;
                SetStatus("正在载入完整历史 · " + messageCount + " 条", false);
                await Task.Yield();
                closing.Token.ThrowIfCancellationRequested();
            } while (true);
        }
        if (messagesPendingLayout)
        {
            bool followAll = followPending;
            messagesPendingLayout = followPending = false;
            PerfLog("phase prelayout=" + perf.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
            LayoutMessages(followAll);
            PerfLog("phase layout=" + perf.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
        }
        connected = true;
        SetStatus("已连接 · " + messageCount + " 条消息 · " + DateTime.Now.ToString("T", CultureInfo.CurrentUICulture), false);
        SetConversationLoading(false, null);
        UpdateButtons();
        PerfLog("load rows=" + messageRows.Count.ToString(CultureInfo.InvariantCulture) + " count=" + messageCount.ToString(CultureInfo.InvariantCulture) + " ms=" + perf.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
    }

    private void RenderState(Dictionary<string, object> state)
    {
        rendering = true;
        try
        {
            long selectedId = Number(state, "activeConversationId");
            string title = null;
            var conversationRows = new List<string[]>();
            var retainedConversations = new HashSet<long>();
            foreach (Dictionary<string, object> row in Rows(state, "conversations"))
            {
                long conversationId = Number(row, "id");
                long latestMessageId = Number(row, "latestMessageId");
                retainedConversations.Add(conversationId);
                conversationLatest[conversationId] = latestMessageId;
                long seen;
                if (!conversationBaselineDone)
                {
                    conversationSeen[conversationId] = latestMessageId;
                }
                else if (conversationId == selectedId)
                {
                    conversationSeen[conversationId] = latestMessageId;
                    conversationUnread.Remove(conversationId);
                }
                else
                {
                    if (!conversationSeen.TryGetValue(conversationId, out seen)) seen = 0;
                    if (latestMessageId > seen) conversationUnread.Add(conversationId);
                    else conversationUnread.Remove(conversationId);
                }
                conversationRows.Add(new string[] { Value(row, "id"), (conversationUnread.Contains(conversationId) ? "● " : "") + Value(row, "title"), "" });
                if (conversationId == selectedId) title = Value(row, "title");
            }
            conversationBaselineDone = true;
            foreach (long stale in new List<long>(conversationSeen.Keys))
                if (!retainedConversations.Contains(stale)) { conversationSeen.Remove(stale); conversationUnread.Remove(stale); conversationLatest.Remove(stale); }
            if (title == null) throw new ChatClientException("当前对话不在历史列表中，请等待重新同步。");
            conversationCount = conversationRows.Count;
            ReconcileList(conversationList, conversationRows);
            ApplyConversation(selectedId, title);
            SelectConversationRow();
            registrationOpen = state.ContainsKey("registrationOpen") && Convert.ToBoolean(state["registrationOpen"], CultureInfo.InvariantCulture);
            registrationButton.Text = registrationOpen ? "关闭新成员登记" : "开启新成员登记";
            registrationButton.AccessibleName = registrationButton.Text;
            agents.Clear();
            int active = 0, pending = 0, mutedCount = 0, thinkingCount = 0, generatingCount = 0;
            var visibleAgents = new List<AgentData>();
            foreach (Dictionary<string, object> row in Rows(state, "agents"))
            {
                object activityObject;
                Dictionary<string, object> activity = row.TryGetValue("activity", out activityObject) ? activityObject as Dictionary<string, object> : null;
                object onlineObject;
                bool online = row.TryGetValue("online", out onlineObject) && onlineObject != null && Convert.ToBoolean(onlineObject, CultureInfo.InvariantCulture);
                var agent = new AgentData
                {
                    Id = Value(row, "id"),
                    Name = Value(row, "name"),
                    Status = Value(row, "status"),
                    Model = Value(row, "model"),
                    Activity = activity == null ? "" : Value(activity, "state"),
                    ActivityDetail = activity == null ? "" : Value(activity, "detail"),
                    Online = online,
                    AvatarHash = Value(row, "avatarHash"),
                    AvatarSvg = avatarSvgByAgent.ContainsKey(Value(row, "id")) ? avatarSvgByAgent[Value(row, "id")] : "",
                };
                agents.Add(agent.Id, agent);
                // Revoked identities stay resolvable for history and audit, but leave the member list.
                if (agent.Status == "revoked") continue;
                if (agent.Status == "active") active++;
                if (agent.Status == "pending") pending++;
                if (agent.Status == "paused") mutedCount++;
                if (agent.Activity == "thinking") thinkingCount++;
                if (agent.Activity == "generating") generatingCount++;
                visibleAgents.Add(agent);
            }
            visibleAgents.Sort(delegate(AgentData left, AgentData right)
            {
                int rank = MemberRank(left.Status).CompareTo(MemberRank(right.Status));
                return rank != 0 ? rank : StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
            });
            currentVisibleAgents = visibleAgents;
            ReconcileMembers(FilterAgents(visibleAgents));
            string heading = "群成员 · " + visibleAgents.Count;
            if (memberHeading.Text != heading)
            {
                memberHeading.Text = heading;
                memberHeading.AccessibleName = heading;
            }
            string summary = visibleAgents.Count == 0 ? "暂无成员 · 开启登记后等待申请" : "已批准 " + active + " · 待审批 " + pending + " · 已禁言 " + mutedCount;
            if (memberSummary.Text != summary) memberSummary.Text = summary;
            string subtitle = "对话 #" + selectedId + "   ·   " + active + " 位可协作" + (thinkingCount > 0 ? "   ·   " + thinkingCount + " 位思考中" : "") + (generatingCount > 0 ? "   ·   " + generatingCount + " 位生成中" : "");
            RenderTaskState(state);
            conversationSummary = subtitle;
            UpdateConversationSummary();
            object pinnedObject;
            Dictionary<string, object> pinned = state.TryGetValue("pinnedMessage", out pinnedObject) ? pinnedObject as Dictionary<string, object> : null;
            pinnedMessageId = pinned == null ? 0 : Number(state, "pinnedMessageId");
            if (pinnedBar != null)
            {
                pinnedBar.Visible = pinned != null && pinnedMessageId > 0;
                if (pinned != null && pinnedMessageId > 0)
                {
                    string pinText = Snippet(Value(pinned, "text"), 80);
                    pinnedLabel.Text = "置顶 · " + DisplayName(Value(pinned, "from")) + "：" + pinText;
                    pinnedLabel.AccessibleName = pinnedLabel.Text;
                }
            }
            RenderRecipients();
            if (auditDialog != null && !auditDialog.IsDisposed && auditList != null && auditEmpty != null)
            {
            var auditRows = new List<string[]>();
            foreach (Dictionary<string, object> row in Rows(state, "audit"))
                auditRows.Add(new string[] { Value(row, "id"), DateText(Value(row, "createdAt")), DisplayName(Value(row, "actor")), AuditActionText(Value(row, "action")), Value(row, "target") == "registration" ? "成员登记" : DisplayName(Value(row, "target")) });
            auditRows.Reverse();
            auditRowsAll = auditRows;
            ApplyAuditFilter();
            }
            UpdateReplyBar();
        }
        finally { rendering = false; }
    }

    private int ConversationDeleteLeft(int index)
    {
        return conversationList.Columns[0].Width;
    }

    private void DrawConversationSubItem(object sender, DrawListViewSubItemEventArgs e)
    {
        bool selected = e.Item.Selected;
        bool hovered = e.ItemIndex == hoverConversationIndex;
        bool canDelete = conversationCount > 1 && !mutating;
        bool danger = hovered && hoverConversationDelete && canDelete;
        int split = conversationList.Columns[0].Width;
        int right = split + conversationList.Columns[1].Width;
        var row = new Rectangle(0, e.Bounds.Top, right, e.Bounds.Height);
        var cell = new Rectangle(e.ColumnIndex == 0 ? 0 : split, row.Top, e.ColumnIndex == 0 ? split : right - split, row.Height);
        Color text = selected ? Color.FromArgb(5, 98, 91) : ink;
        Color back = selected ? Color.FromArgb(221, 242, 238) : Color.FromArgb(238, 243, 248);
        if (HighContrast) { back = SystemColors.Highlight; text = selected || hovered ? SystemColors.HighlightText : SystemColors.WindowText; }
        var g = e.Graphics;
        GraphicsState state = g.Save();
        try
        {
            // Both native subitems paint their slice of the same rounded selection.
            g.SetClip(cell, CombineMode.Intersect);
            using (var brush = new SolidBrush(conversationList.BackColor)) g.FillRectangle(brush, cell);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (selected || hovered)
            {
                using (var path = RoundedPath(Rectangle.Inflate(row, -1, -Scaled(2)), Scaled(9)))
                using (var brush = new SolidBrush(back)) g.FillPath(brush, path);
            }
            if (e.ColumnIndex == 0)
            {
                var label = Rectangle.Inflate(cell, -Scaled(9), 0);
                TextRenderer.DrawText(g, e.Item.Text, conversationList.Font, label, text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                if (conversationList.Focused && e.Item.Focused) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(cell, -Scaled(5), -Scaled(5)));
                return;
            }
            if (danger && !HighContrast)
            {
                int side = Math.Min(Scaled(26), cell.Height - 2);
                var hit = new Rectangle(cell.Left + (cell.Width - side) / 2, cell.Top + (cell.Height - side) / 2, side, side);
                using (var path = RoundedPath(hit, Scaled(7)))
                using (var fill = new SolidBrush(Color.FromArgb(255, 232, 230))) g.FillPath(fill, path);
            }
            Color glyph = !canDelete ? Color.FromArgb(151, 169, 175) : danger ? Color.FromArgb(169, 48, 44) : muted;
            DrawConversationDeleteGlyph(g, cell, HighContrast ? (canDelete ? text : SystemColors.GrayText) : glyph);
        }
        finally { g.Restore(state); }
    }

    // 垃圾桶图标：桶身、桶盖、提手全部用 GraphicsPath 绘制，始终居中在对话行右侧 gutter 内。
    private void DrawConversationDeleteGlyph(Graphics graphics, Rectangle slot, Color color)
    {
        int width = Scaled(14);
        int height = Scaled(16);
        var box = new Rectangle(slot.Left + Math.Max(0, (slot.Width - width) / 2), slot.Top + Math.Max(0, (slot.Height - height) / 2), width, height);
        float unit = Math.Max(0.5f, box.Width / 14f);
        GraphicsState state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(color, Math.Max(1.5f, unit * 1.5f)))
            using (GraphicsPath handle = new GraphicsPath())
            using (GraphicsPath lid = new GraphicsPath())
            using (GraphicsPath body = new GraphicsPath())
            using (var fill = new SolidBrush(Color.FromArgb(24, color)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                handle.AddArc(new RectangleF(box.Left + unit * 5f, box.Top + unit * 1.5f, unit * 4f, unit * 6f), 180f, 180f);
                lid.AddLine(box.Left + unit * 1.5f, box.Top + unit * 4.5f, box.Left + unit * 12.5f, box.Top + unit * 4.5f);
                body.AddLine(box.Left + unit * 2.5f, box.Top + unit * 6f, box.Left + unit * 4f, box.Top + unit * 15.5f);
                body.AddLine(box.Left + unit * 4f, box.Top + unit * 15.5f, box.Left + unit * 10f, box.Top + unit * 15.5f);
                body.AddLine(box.Left + unit * 10f, box.Top + unit * 15.5f, box.Left + unit * 11.5f, box.Top + unit * 6f);
                body.AddLine(box.Left + unit * 11.5f, box.Top + unit * 6f, box.Left + unit * 2.5f, box.Top + unit * 6f);
                graphics.DrawPath(pen, handle);
                graphics.DrawPath(pen, lid);
                graphics.FillPath(fill, body);
                graphics.DrawPath(pen, body);
            }
        }
        finally
        {
            graphics.Restore(state);
        }
    }

    private ListViewItem ConversationItemAtGutter(int x, int y)
    {
        return conversationList.GetItemAt(Math.Max(1, conversationList.Columns[0].Width - 2), y);
    }

    private void ConversationMouseDown(object sender, MouseEventArgs e)
    {
        ListViewItem item = ConversationItemAtGutter(e.X, e.Y);
        suppressConversationSelection = item != null && e.Button == MouseButtons.Left && e.X >= ConversationDeleteLeft(item.Index);
    }

    private void ConversationMouseMove(object sender, MouseEventArgs e)
    {
        ListViewItem item = ConversationItemAtGutter(e.X, e.Y);
        int index = item == null ? -1 : item.Index;
        bool onDelete = item != null && e.X >= ConversationDeleteLeft(item.Index);
        if (index != hoverConversationIndex || onDelete != hoverConversationDelete)
        {
            int old = hoverConversationIndex;
            hoverConversationIndex = index;
            hoverConversationDelete = onDelete;
            if (old >= 0 && old < conversationList.Items.Count) conversationList.Invalidate(conversationList.GetItemRect(old));
            if (index >= 0) conversationList.Invalidate(conversationList.GetItemRect(index));
        }
        conversationList.Cursor = onDelete && conversationCount > 1 && !mutating ? Cursors.Hand : Cursors.Default;
    }

    private async void ConversationMouseUp(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            suppressConversationSelection = false;
            return;
        }
        ListViewItem item = ConversationItemAtGutter(e.X, e.Y);
        bool onDelete = item != null && e.X >= ConversationDeleteLeft(item.Index);
        bool suppressed = suppressConversationSelection;
        suppressConversationSelection = false;
        if (!onDelete)
        {
            if (suppressed) RestoreConversationSelection();
            return;
        }
        if (conversationCount <= 1 || mutating)
        {
            ShowConversationDeleteError();
            RestoreConversationSelection();
            return;
        }
        long id;
        if (!Int64.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return;
        if (MessageBox.Show(this, "删除对话「" + item.Text + "」及其全部消息和任务？此操作不可恢复。", "删除对话", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            await DeleteConversationAsync(id);
        else
            RestoreConversationSelection();
    }

    private async void ConversationKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Delete || conversationList.SelectedItems.Count == 0) return;
        e.Handled = true;
        e.SuppressKeyPress = true;
        if (conversationCount <= 1 || mutating)
        {
            ShowConversationDeleteError();
            return;
        }
        ListViewItem item = conversationList.SelectedItems[0];
        long id;
        if (!Int64.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return;
        if (MessageBox.Show(this, "删除对话「" + item.Text + "」及其全部消息和任务？此操作不可恢复。", "删除对话", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            await DeleteConversationAsync(id);
    }

    private void RestoreConversationSelection()
    {
        rendering = true;
        try { SelectConversationRow(); } finally { rendering = false; }
    }

    private void ShowConversationDeleteError()
    {
        errorLabel.Text = "至少需要保留一个对话，无法删除最后一个对话。";
        errorLabel.AccessibleName = errorLabel.Text;
        errorLabel.Visible = true;
    }

    private async Task DeleteConversationAsync(long id)
    {
        await MutateAsync("api/admin/conversations/" + id.ToString(CultureInfo.InvariantCulture) + "/delete", new Dictionary<string, object>(), "对话已删除。", delegate(Dictionary<string, object> result) { drafts.Remove(id); attachmentDrafts.Remove(id); });
    }

    private static int MemberRank(string status)
    {
        switch (status)
        {
            case "pending": return 0;
            case "paused": return 1;
            case "active": return 2;
            default: return 3;
        }
    }

    private void ReconcileMembers(List<AgentData> visible)
    {
        var retained = new HashSet<string>();
        memberList.SuspendLayout();
        try
        {
            foreach (AgentData agent in visible)
            {
                retained.Add(agent.Id);
                MemberRow row;
                if (!memberRows.TryGetValue(agent.Id, out row))
                {
                    row = new MemberRow(agent.Id);
                    row.Perform = delegate(string status) { var ignored = ChangeAgentAsync(row.AgentId, status); };
                    row.MentionRequested = delegate(string name) { InsertMentionName(name); };
                    row.TimelineRequested = delegate(string agentId) { ShowSearchDialog(agentId); };
                    memberRows.Add(agent.Id, row);
                    memberList.Controls.Add(row);
                }
                row.UpdateMember(agent.Name, agent.Status, agent.Model, agent.Online, agent.Activity, agent.ActivityDetail, connected && !mutating && !stopping, agent.AvatarHash, agent.AvatarSvg);
            }
            var removed = new List<string>();
            foreach (string id in memberRows.Keys)
                if (!retained.Contains(id)) removed.Add(id);
            foreach (string id in removed)
            {
                MemberRow row = memberRows[id];
                memberRows.Remove(id);
                memberList.Controls.Remove(row);
                row.Dispose();
            }
        }
        finally { memberList.ResumeLayout(true); }
        memberEmpty.Visible = visible.Count == 0;
        memberEmpty.Text = visible.Count == 0
            ? (memberFilter != null && memberFilter.Text.Trim().Length > 0 ? "没有匹配的成员" : "暂无成员\r\n开启登记后，等待智能体申请")
            : "";
        LayoutMemberRows();
    }

    private int Scaled(int value)
    {
        return (int)Math.Round(value * DeviceDpi / 96.0);
    }

    private void LayoutMemberRows()
    {
        if (memberList == null || layingOutMembers) return;
        layingOutMembers = true;
        try
        {
            int gap = Scaled(6);
            int content = 0;
            foreach (Control control in memberList.Controls) content += control.Height + gap;
            memberContentHeight = Math.Max(0, content - gap);
            int limit = Math.Max(0, memberContentHeight - memberList.ClientSize.Height);
            int width = Math.Max(140, memberList.ClientSize.Width - (limit > 0 ? Scaled(12) : 0));
            if (memberScrollOffset > limit) memberScrollOffset = limit;
            if (memberScrollOffset < 0) memberScrollOffset = 0;
            int y = -memberScrollOffset;
            foreach (Control control in memberList.Controls)
            {
                control.SetBounds(0, y, width, control.Height);
                y += control.Height + gap;
            }
        }
        finally { layingOutMembers = false; }
        UpdateMemberScrollbar();
        LayoutMemberScrollbar();
    }

    private void SetMemberScrollOffset(int value)
    {
        int limit = Math.Max(0, memberContentHeight - memberList.ClientSize.Height);
        int clamped = Math.Min(Math.Max(0, value), limit);
        if (clamped == memberScrollOffset) return;
        memberScrollOffset = clamped;
        LayoutMemberRows();
    }

    private void ScrollMembers(int delta)
    {
        SetMemberScrollOffset(memberScrollOffset + delta);
    }

    private void LayoutMemberScrollbar()
    {
        if (memberScroll == null || memberScroll.Parent == null) return;
        int width = Scaled(9), pad = Scaled(1);
        memberScroll.SetBounds(memberScroll.Parent.ClientSize.Width - width - pad, pad, width, Math.Max(12, memberScroll.Parent.ClientSize.Height - pad * 2));
        if (memberScroll.Visible) memberScroll.BringToFront();
    }

    private void UpdateMemberScrollbar()
    {
        if (memberScroll == null || memberList == null) return;
        memberScroll.SetState(memberContentHeight, memberList.ClientSize.Height, memberScrollOffset);
    }

    private static void ReconcileList(ListView list, List<string[]> rows)
    {
        if (list.Items.Count == rows.Count)
        {
            bool unchanged = true;
            for (int i = 0; unchanged && i < rows.Count; i++)
            {
                var item = list.Items[i];
                var row = rows[i];
                unchanged = item.Name == row[0] && item.SubItems.Count == row.Length - 1;
                for (int j = 1; unchanged && j < row.Length; j++) unchanged = item.SubItems[j - 1].Text == row[j];
            }
            if (unchanged) return;
        }
        string selected = list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Name;
        string top = list.TopItem == null ? null : list.TopItem.Name;
        var retained = new HashSet<string>();
        list.BeginUpdate();
        try
        {
            for (int index = 0; index < rows.Count; index++)
            {
                string[] row = rows[index];
                retained.Add(row[0]);
                ListViewItem item = list.Items[row[0]];
                if (item == null)
                {
                    item = new ListViewItem(row[1]) { Name = row[0] };
                    for (int column = 2; column < row.Length; column++) item.SubItems.Add(row[column]);
                    list.Items.Insert(Math.Min(index, list.Items.Count), item);
                }
                else
                {
                    for (int column = 1; column < row.Length; column++)
                        if (item.SubItems[column - 1].Text != row[column]) item.SubItems[column - 1].Text = row[column];
                }
                item.ToolTipText = String.Join(" · ", row, 1, row.Length - 1);
            }
            for (int index = list.Items.Count - 1; index >= 0; index--)
                if (!retained.Contains(list.Items[index].Name)) list.Items.RemoveAt(index);
            if (selected != null && list.Items.ContainsKey(selected)) list.Items[selected].Selected = true;
            if (top != null && list.Items.ContainsKey(top)) list.TopItem = list.Items[top];
        }
        finally { list.EndUpdate(); list.Invalidate(); }
    }

    private void DrawRecipientItem(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) { e.DrawBackground(); return; }
        Recipient item = recipientBox.Items[e.Index] as Recipient;
        string text = item == null ? string.Empty : item.Label;
        Rectangle bounds = e.Bounds;
        bounds.Inflate(-4, 0);
        bool selected = (e.State & DrawItemState.Selected) != 0;
        bool field = (e.State & DrawItemState.ComboBoxEdit) != 0;
        if (field && selected && !HighContrast)
        {
            e.Graphics.Clear(recipientBox.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle highlight = Rectangle.Inflate(e.Bounds, -1, -2);
            if (highlight.Width > 2 && highlight.Height > 2)
                using (GraphicsPath path = RoundedPath(highlight, Math.Min(Scaled(8), highlight.Height)))
                using (var brush = new SolidBrush(SystemColors.Highlight)) e.Graphics.FillPath(brush, path);
        }
        else e.DrawBackground();
        Color color = selected ? SystemColors.HighlightText : recipientBox.ForeColor;
        TextRenderer.DrawText(e.Graphics, text, e.Font == null ? recipientBox.Font : e.Font, bounds, color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
    }

    private void RenderRecipients()
    {
        Recipient selected = recipientBox.SelectedItem as Recipient;
        string selectedId = selected == null ? null : selected.Id;
        RenderRecipients(selectedId);
    }

    private void RenderRecipients(string selectedId)
    {
        var options = new List<Recipient>();
        options.Add(new Recipient(null, "广播 · 所有已批准成员", true));
        foreach (AgentData agent in agents.Values)
            if (agent.Status == "active") options.Add(new Recipient(agent.Id, "定向 · " + agent.Name, true));
        if (selectedId != null && !options.Exists(delegate(Recipient option) { return option.Id == selectedId; }))
            options.Add(new Recipient(selectedId, "定向 · " + DisplayName(selectedId) + "（当前不可发送）", false));
        var signature = new StringBuilder();
        foreach (Recipient option in options) signature.Append(option.Id).Append('\n').Append(option.Label).Append('\n');
        signature.Append("selected:").Append(selectedId);
        Recipient current = recipientBox.SelectedItem as Recipient;
        if (signature.ToString() == recipientsSignature && current != null && current.Id == selectedId) return;
        recipientsSignature = signature.ToString();
        recipientBox.BeginUpdate();
        try
        {
            recipientBox.Items.Clear();
            int selection = 0;
            for (int index = 0; index < options.Count; index++)
            {
                recipientBox.Items.Add(options[index]);
                if (options[index].Id == selectedId) selection = index;
            }
            recipientBox.SelectedIndex = selection;
        }
        finally { recipientBox.EndUpdate(); recipientBox.Invalidate(); }
    }

    private async Task<byte[]> DownloadAttachmentAsync(string id, CancellationToken token)
    {
        activeRequests++;
        try
        {
            using (HttpResponseMessage response = await client.GetAsync("api/attachments/" + Uri.EscapeDataString(id), HttpCompletionOption.ResponseHeadersRead, token))
            {
                if (!response.IsSuccessStatusCode) throw new ChatClientException("附件下载失败（HTTP " + (int)response.StatusCode + "）。");
                if (response.Content.Headers.ContentLength > 10L * 1024 * 1024) throw new ChatClientException("附件超过 10 MiB。 ");
                using (Stream input = await response.Content.ReadAsStreamAsync())
                using (var output = new MemoryStream())
                {
                    byte[] buffer = new byte[81920];
                    int count;
                    while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token)) != 0)
                    {
                        if (output.Length + count > 10L * 1024 * 1024) throw new ChatClientException("附件超过 10 MiB。 ");
                        output.Write(buffer, 0, count);
                    }
                    return output.ToArray();
                }
            }
        }
        finally { activeRequests--; }
    }

    private async Task SaveAttachmentAsync(string id, string name, Form owner = null)
    {
        try
        {
            string suggested = System.Text.RegularExpressions.Regex.IsMatch(name, @"(?i)^(?!(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$))[\p{L}\p{N}_-][\p{L}\p{N}_. -]{0,150}\.[a-z0-9]{1,10}$") ? name : "attachment.txt";
            using (var dialog = new SaveFileDialog { FileName = suggested, Title = "保存附件", RestoreDirectory = true })
            {
                if (dialog.ShowDialog(owner ?? this) != DialogResult.OK) return;
                byte[] bytes = await DownloadAttachmentAsync(id, closing.Token);
                string path = dialog.FileName;
                bool saved = false;
                try {
                    await Task.Run(delegate {
                        if (String.Equals(Path.GetFullPath(path), locationIndex, StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择其他文件名。");
                        File.WriteAllBytes(path, bytes);
                        saved = true;
                        using (var sha = System.Security.Cryptography.SHA256.Create())
                            File.AppendAllText(locationIndex, id + "\t" + HashText(sha.ComputeHash(bytes)) + "\t" + path + Environment.NewLine);
                    });
                } catch (Exception ex) {
                    if (!saved) throw;
                    MessageBox.Show(owner ?? this, "文件已保存到 " + path + "，但无法记录位置：" + FriendlyError(ex), "保存附件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                SetStatus("已保存到 " + path, false);
            }
        }
        catch (Exception ex) { if (!stopping) MessageBox.Show(owner ?? this, FriendlyError(ex), "保存附件", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }



    private async Task ShowHistoryPageAsync(bool latest)
    {
        if (loadingHistory || stopping || activeConversationId <= 0 || (!latest && messageRows.Count == 0)) return;
        long conversationId = activeConversationId;
        long boundary;
        if (latest)
        {
            if (cursor == Int64.MaxValue) return;
            boundary = cursor + 1;
        }
        else if (!Int64.TryParse(messageRows[0].Name.Substring("Message_".Length), out boundary)) return;
        loadingHistory = true;
        if (olderHistoryButton != null) olderHistoryButton.Enabled = false;
        jumpLatest.Enabled = false;
        bool entered = false;
        try
        {
            await requestGate.WaitAsync(closing.Token);
            entered = true;
            if (conversationId != activeConversationId) return;
            if (latest)
            {
                if (cursor == Int64.MaxValue) return;
                boundary = cursor + 1;
            }
            var page = await RequestAsync("api/messages?conversationId=" + conversationId.ToString(CultureInfo.InvariantCulture) + "&before=" + boundary.ToString(CultureInfo.InvariantCulture) + "&limit=20", null);
            if (conversationId != activeConversationId || Number(page, "conversationId") != conversationId) return;
            var rows = new List<Dictionary<string, object>>();
            foreach (Dictionary<string, object> item in Rows(page, "messages"))
            {
                if (Number(item, "conversationId") != conversationId || Number(item, "id") >= boundary)
                    throw new ChatClientException("历史消息数据不一致，已保留当前显示。");
                rows.Add(item);
            }
            if (rows.Count == 0 && !latest)
            {
                hiddenMessages = 0;
                LayoutMessages(false);
                SetStatus("已经是最早的消息。", false);
                return;
            }
            ReplacePage(rows, Number(page, "earliest_available_id"), !latest, latest);
            SetStatus(latest ? "已返回最新消息。" : "正在查看较早消息。", false);
        }
        catch (Exception ex) { if (!stopping && conversationId == activeConversationId) SetStatus("加载历史失败 · " + FriendlyError(ex), true); }
        finally
        {
            if (entered) requestGate.Release();
            loadingHistory = false;
            suppressAttention = false;
            if (olderHistoryButton != null) olderHistoryButton.Enabled = true;
            jumpLatest.Enabled = true;
        }
    }

    private int AppendMessages(IEnumerable<Dictionary<string, object>> rows)
    {
        var incoming = new List<Dictionary<string, object>>();
        foreach (var data in rows)
        {
            long id = Number(data, "id");
            // Incoming messages can invalidate an outgoing proposal, never create one.
            if (discussion != null && id > discussion.MessageId && Value(data, "from") == "admin" && Value(data, "kind") != "collaboration") discussion = null;
            if (id > cursor) incoming.Add(data);
        }
        int added = incoming.Count;
        if (added == 0) return 0;
        bool follow = messageRows.Count == 0 || (!browsingHistory && (messagesPendingLayout ? followPending : messageHistory.AtBottom));
        if (follow && !suppressAttention && messageRows.Exists(delegate(MessageRow row) { return row.SelectingText; })) follow = false;
        if (connected && cursor > 0) NoteNewMessages(added);
        messageCount += added;
        if (!follow && !suppressAttention)
        {
            unreadBelow += added;
            // Don't evict the row being read. Once the bounded live window fills, freeze
            // this page and let the normal latest-page action catch up from the server.
            if (browsingHistory || messageRows.Count + added > 30)
            {
                browsingHistory = true;
                UpdateReadingStatus();
                return added;
            }
        }
        followPending = follow;
        int skip = Math.Max(0, added - 30);
        hiddenMessages += skip;
        messageHistory.SuspendLayout();
        try
        {
            while (messageRows.Count + added - skip > 30)
            {
                messageRows[0].Dispose();
                messageRows.RemoveAt(0);
                hiddenMessages++;
            }
            for (int i = skip; i < added; i++)
            {
                var data = incoming[i];
                long id = Number(data, "id");
                string from = Value(data, "from"), to = Value(data, "to");
                string name = DisplayName(from), text = Value(data, "text");
                bool routeKnown = data.ContainsKey("to");
                bool directed = routeKnown && !String.IsNullOrEmpty(to);
                string route = !routeKnown ? "路由未知" : directed ? "定向 · " + name + " → " + DisplayName(to) + "（管理员可见）" : "广播";
                long replyTo = Number(data, "replyTo");
                if (replyTo > 0) route += " · 回复 #" + replyTo.ToString(CultureInfo.InvariantCulture);
                object mentionedValue;
                var mentions = data.TryGetValue("mentions", out mentionedValue) ? mentionedValue as System.Collections.IEnumerable : null;
                if (mentions != null)
                {
                    var mentionedNames = new List<string>();
                    foreach (object mentioned in mentions) if (mentioned != null) mentionedNames.Add(DisplayName(Convert.ToString(mentioned, CultureInfo.InvariantCulture)));
                    if (mentionedNames.Count > 0) route += " · @ " + String.Join("、", mentionedNames.ToArray());
                }
                if (!String.IsNullOrEmpty(Value(data, "editedAt"))) route += " · 已编辑";
                string created = Value(data, "createdAt");
                DateTimeOffset sent;
                string time = DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out sent)
                    ? sent.LocalDateTime.ToString(sent.LocalDateTime.Date == DateTime.Today ? "HH:mm:ss" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : DateText(created);
                string avatarSvg;
                avatarSvgByAgent.TryGetValue(from, out avatarSvg);
                var row = new MessageRow(id, name, route, time, text, from == "admin", directed, replyTo > 0, Font, from, avatarSvg, Value(data, "kind") == "collaboration");
                row.ReplyRequested = delegate(MessageRow source) { SetReplyTarget(source.Id, source.SenderName, source.MessageText); };
                row.DeleteRequested = delegate(MessageRow source) { var ignored = DeleteMessageAsync(source.Id); };
                row.EditRequested = delegate(MessageRow source) { var ignored = EditMessageAsync(source.Id, source.MessageText); };
                row.PinRequested = delegate(MessageRow source) { var ignored = SetPinnedAsync(source.Id, true); };
                foreach (Dictionary<string, object> attachment in Rows(data, "attachments"))
                {
                    string attachmentId = Value(attachment, "id"), attachmentName = Value(attachment, "name"), contentType = Value(attachment, "contentType");
                    if (String.IsNullOrEmpty(attachmentId)) continue;
                    row.AddAttachment(attachmentName, contentType, delegate(CancellationToken token) { return DownloadAttachmentAsync(attachmentId, token); }, async delegate { await SaveAttachmentAsync(attachmentId, attachmentName); });
                }
                messageRows.Add(row);
                messageHistory.Controls.Add(row);
            }
            newTranscript = messagesPendingLayout = true;
            if (loadingOverlay != null) loadingOverlay.Visible = false;
        }
        finally { messageHistory.ResumeLayout(false); }
        return added;
    }

    private bool layingOutMessages, layoutQueued, messagesPendingLayout, followPending, newTranscript;
    private bool followingTail = true;
    private int hiddenMessages;

    private void SafeBeginInvoke(Action action)
    {
        if (action == null || IsDisposed || !IsHandleCreated || !messageHistory.IsHandleCreated) return;
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    private void UpdateReadingStatus()
    {
        followingTail = !browsingHistory && messageHistory.AtBottom;
        if (followingTail) unreadBelow = 0;
        jumpLatest.Visible = !followingTail;
        string text = unreadBelow == 0 ? "返回最新消息" : unreadBelow.ToString(CultureInfo.InvariantCulture) + " 条新消息 · 返回最新";
        if (jumpLatest.Text != text) { jumpLatest.Text = text; jumpLatest.AccessibleName = text; }
    }

    private void QueueMessageLayout()
    {
        if (layoutQueued || layingOutMessages || stopping || messageRows.Count == 0 || !IsHandleCreated) return;
        layoutQueued = true;
        SafeBeginInvoke(delegate
        {
            if (!layoutQueued || stopping || IsDisposed) return;
            layoutQueued = false;
            if (messageRows.Count != 0) LayoutMessages(followingTail);
        });
    }

    private void ToggleMessage(MessageRow row)
    {
        int top = row.Top;
        LayoutMessages(false);
        if (!row.IsDisposed)
        {
            int viewport = messageHistory.ClientSize.Height;
            int targetTop = Math.Max(0, Math.Min(top, viewport - row.Height));
            if (row.Top != targetTop)
                messageHistory.AutoScrollPosition = new Point(0, Math.Max(0, -messageHistory.AutoScrollPosition.Y + row.Top - targetTop));
        }
        UpdateReadingStatus();
    }

    private void LayoutMessages(bool follow)
    {
        if (layingOutMessages || stopping) return;
        layoutQueued = false;
        layingOutMessages = true;
        int scroll = -messageHistory.AutoScrollPosition.Y;
        int? scrollTarget = null;
        MessageRow anchor = follow ? null : messageRows.Find(delegate(MessageRow row) { return row.Bottom > 0; });
        int anchorY = anchor == null ? 0 : anchor.Top;
        int width = Math.Max(260, messageHistory.ClientSize.Width - 2);
        float scale = DeviceDpi / 96f;
        try
        {
            messageHistory.SuspendLayout();
            try
            {
                int total = 0;
                foreach (MessageRow row in messageRows) { row.SetRowWidth(width, scale); total += row.Height; }
                // Native child coordinates are signed 16-bit. Trim at the far end from the reader.
                while (messageRows.Count > 1 && total > 29800)
                {
                    bool dropFirst = follow || (anchor != null && messageRows[0] != anchor);
                    int index = dropFirst ? 0 : messageRows.Count - 1;
                    MessageRow dropped = messageRows[index];
                    total -= dropped.Height;
                    messageRows.RemoveAt(index);
                    dropped.Dispose();
                    newTranscript = true;
                    if (dropFirst) hiddenMessages++;
                    else browsingHistory = true;
                }
                int y = Scaled(8);
                if (hiddenMessages > 0 && olderHistoryButton == null)
                {
                    olderHistoryButton = MakeToolbarButton("OlderHistoryButton", "加载更早消息", true, Scaled(150));
                    olderHistoryButton.Click += async delegate { await ShowHistoryPageAsync(false); };
                    messageHistory.Controls.Add(olderHistoryButton);
                }
                if (olderHistoryButton != null)
                {
                    olderHistoryButton.Visible = hiddenMessages > 0;
                    if (hiddenMessages > 0)
                    {
                        olderHistoryButton.SetBounds((width - Scaled(150)) / 2, y - scroll, Scaled(150), Scaled(30));
                        y += Scaled(36);
                    }
                }
                StringBuilder visible = newTranscript ? new StringBuilder() : null;
                foreach (MessageRow row in messageRows)
                {
                    if (row == anchor && scroll > 0) scrollTarget = y - anchorY;
                    if (row.Top != y - scroll) row.Top = y - scroll;
                    y += row.Height;
                    if (visible != null) visible.Append('#').Append(row.Id).Append(' ').AppendLine(row.AccessibleName);
                }
                if (visible != null) { messageHistory.AccessibleName = visible.ToString(); newTranscript = false; }
                Size extent = new Size(0, y + Scaled(6));
                if (messageHistory.AutoScrollMinSize != extent) messageHistory.AutoScrollMinSize = extent;
            }
            finally { messageHistory.ResumeLayout(true); }
            int target = follow ? messageHistory.AutoScrollMinSize.Height : scrollTarget ?? scroll;
            target = Math.Max(0, Math.Min(target, messageHistory.AutoScrollMinSize.Height - messageHistory.ClientSize.Height));
            if (-messageHistory.AutoScrollPosition.Y != target) messageHistory.AutoScrollPosition = new Point(0, target);
            UpdateReadingStatus();
        }
        finally { layingOutMessages = false; }
        if (width != Math.Max(260, messageHistory.ClientSize.Width - 2)) QueueMessageLayout();
    }

    private void UpdateButtons()
    {
        if (registrationButton == null || sendButton == null) return;
        bool ready = connected && !mutating && !stopping;
        tasksButton.Enabled = taskSnapshotReady && !stopping;
        resultsButton.Enabled = taskSnapshotReady && hasResults && ready;
        UpdateTaskButtons();
        newConversationButton.Enabled = ready;
        conversationList.Enabled = ready;
        messageInput.ReadOnly = mutating || activeConversationId <= 0;
        recipientBox.Enabled = ready && activeConversationId > 0;
        registrationButton.Enabled = ready;
        foreach (MemberRow row in memberRows.Values) row.SetEnabled(ready);
        int visibleMembers = 0, pendingMembers = 0;
        foreach (AgentData agent in agents.Values)
        {
            if (agent.Status == "revoked") continue;
            visibleMembers++;
            if (agent.Status == "pending") pendingMembers++;
        }
        bulkApproveButton.Enabled = ready && pendingMembers > 0;
        bulkRevokeButton.Enabled = ready && visibleMembers > 0;
        Recipient recipient = recipientBox.SelectedItem as Recipient;
        bool broadcast = recipient != null && recipient.Id == null;
        commandButton.Visible = broadcast;
        commandButton.Enabled = ready && activeConversationId > 0;
        List<PendingAttachment> pending;
        int attachmentCount = attachmentDrafts.TryGetValue(activeConversationId, out pending) ? pending.Count : 0;
        attachmentButton.Enabled = ready && activeConversationId > 0;
        clearAttachmentButton.Visible = attachmentCount > 0;
        clearAttachmentButton.Enabled = !mutating && !stopping && attachmentCount > 0;
        attachmentLabel.Cursor = attachmentCount > 0 ? Cursors.Hand : Cursors.Default;
        if (attachmentCount > 0)
        {
            var names = new List<string>();
            foreach (PendingAttachment item in pending) names.Add(System.IO.Path.GetFileName(item.Path));
            string allNames = String.Join("\r\n", names.ToArray());
            attachmentLabel.AutoEllipsis = true;
            attachmentLabel.Text = attachmentCount + " 个附件 · " + String.Join("、", names.ToArray());
            attachmentLabel.AccessibleName = "已选择 " + attachmentCount + " 个附件：" + String.Join("、", names.ToArray());
            attachmentLabel.AccessibleDescription = "点击查看全部文件名；右键清除附件草稿";
            attachmentToolTip.SetToolTip(attachmentLabel, allNames);
        }
        UpdateSendButton();
    }

    private void UpdateComposeHint()
    {
        if (sendButton != null) UpdateComposeHint(DispatchGoal(messageInput.Text));
    }

    private void UpdateComposeHint(string goal)
    {
        List<PendingAttachment> pending;
        bool hasAttachments = attachmentDrafts.TryGetValue(activeConversationId, out pending) && pending.Count > 0;
        var recipient = recipientBox.SelectedItem as Recipient;
        bool broadcast = recipient != null && recipient.Id == null;
        if (goal == null && discussion != null && CanDispatch() && messageInput.TextLength == 0) goal = discussion.Goal;
        string preview = goal == null ? null : (messageInput.TextLength == 0 ? "待确认：" : "任务：") + goal;
        if (attachmentToolTip.GetToolTip(sendButton) != (preview ?? "")) attachmentToolTip.SetToolTip(sendButton, preview);
        sendButton.AccessibleDescription = preview;
        if (hasAttachments) return;
        if (goal != null)
        {
            attachmentLabel.ShowKeys = false;
            attachmentLabel.AutoEllipsis = true;
            attachmentLabel.Text = attachmentLabel.AccessibleName = preview;
            attachmentLabel.AccessibleDescription = goal;
            if (attachmentToolTip.GetToolTip(attachmentLabel) != preview) attachmentToolTip.SetToolTip(attachmentLabel, preview);
            return;
        }
        string hint = broadcast ? "回车发送 · Ctrl+回车换行" : "定向发送 · 协作指令仅适用于广播";
        attachmentLabel.ShowKeys = broadcast;
        string shortHint = broadcast ? "回车发送" : "定向发送";
        attachmentLabel.AutoEllipsis = false;
        int width = attachmentLabel.ClientSize.Width;
        attachmentLabel.Text = width >= TextRenderer.MeasureText(hint, attachmentLabel.Font).Width ? hint :
            width >= TextRenderer.MeasureText(shortHint, attachmentLabel.Font).Width ? shortHint : "";
        attachmentLabel.AccessibleName = hint;
        attachmentLabel.AccessibleDescription = "尚未选择附件";
        if (attachmentToolTip != null) attachmentToolTip.SetToolTip(attachmentLabel, null);
    }

    private void UpdateSendButton()
    {
        var recipient = recipientBox.SelectedItem as Recipient;
        List<PendingAttachment> pending;
        bool eligible = CanDispatch();
        if (!connected) discussion = null;
        string goal = DispatchGoal(messageInput.Text);
        string prefix = goal == null ? "" : TaskPrefix(goal);
        UpdateComposeHint(goal);
        string caption = prefix == "" ? "发送" : prefix == "/任务 " ? "发任务" : "网页实测";
        if (sendButton.Text != caption) sendButton.Text = sendButton.AccessibleName = caption;
        ((HintBox)messageInput).Hint = eligible ? "输入消息或直接说目标，例如：帮我写一份上线清单" : "输入消息，@ 提及成员";
        sendButton.Enabled = connected && !mutating && !stopping && activeConversationId > 0 && recipient != null && recipient.Available &&
            (!String.IsNullOrWhiteSpace(messageInput.Text) || (attachmentDrafts.TryGetValue(activeConversationId, out pending) && pending.Count > 0));
    }

    private void MarkUncertainOperation()
    {
        uncertainOperation = true;
        uncertaintyRevision++;
        if (confirmUncertainButton != null) confirmUncertainButton.Visible = confirmUncertainButton.Enabled = true;
    }

    private void SetStatus(string text, bool error)
    {
        if (error && !connected)
        {
            progressReport.Text = taskSnapshotReady ? "仅显示上次同步数据" : "未连接";
            if (!taskSnapshotReady) progressTitle.Text = "无法同步任务";
            if (taskDialog != null) taskDialogTitle.Text = "连接异常，显示上次同步数据 · " + groupTitle.Text;
        }
        statusLabel.Text = text;
        statusLabel.AccessibleName = text;
        statusLabel.ForeColor = HighContrast ? SystemColors.ControlText : error ? Color.FromArgb(177, 50, 40) : muted;
        connectionLabel.Text = error ? "●  连接异常" : connected ? "●  本机已连接" : "●  正在连接";
        connectionLabel.AccessibleName = connectionLabel.Text;
        connectionLabel.ForeColor = HighContrast ? SystemColors.ControlText : error ? Color.FromArgb(177, 50, 40) : connected ? green : muted;
    }

    private static string FriendlyError(Exception error)
    {
        if (error is TaskCanceledException || error is OperationCanceledException) return "请求超时，请检查本机服务。";
        if (error is HttpRequestException) return "无法连接本机服务，请检查聊天室服务是否仍在运行。";
        if (error is ChatClientException) return error.Message;
        return "客户端处理请求时发生异常（错误代码 0x" + error.HResult.ToString("X8", CultureInfo.InvariantCulture) + "），请检查服务状态后重新打开聊天室。";
    }

    private sealed class ChatClientException : Exception
    {
        public ChatClientException(string message) : base(message) { }
    }

    private static string AuditActionText(string action)
    {
        switch (action)
        {
            case "conversation.create": return "新建对话";
            case "conversation.activate": return "切换对话";
            case "conversation.delete": return "删除对话";
            case "conversation.rename": return "重命名对话";
            case "registration.open": return "开启成员登记";
            case "registration.close": return "关闭成员登记";
            case "agent.join": return "申请加入";
            case "agent.active": return "批准或解禁";
            case "agent.paused": return "禁言成员";
            case "agent.revoked": return "撤销成员";
            case "agent.avatar": return "更新头像";
            case "message.delete": return "删除消息";
            case "message.edit": return "编辑消息";
            case "message.pin": return "置顶消息";
            case "message.unpin": return "取消置顶";
            case "task.create": return "创建任务";
            case "task.claim": return "认领任务";
            case "task.release": return "释放任务";
            case "task.complete": return "完成任务";
            case "task.reopen": return "重新打开任务";
            case "task.assign": return "指派任务";
            case "task.delete": return "删除任务";
            default: return "其他操作";
        }
    }

    private static string ApiErrorText(int status, string error)
    {
        switch (error)
        {
            case "Agent not found.": return "成员不存在。";
            case "Recipient not found.": return "消息接收者不存在。";
            case "Recipient is not active.": return "接收者当前未获批准或已被禁言、撤销，请查看最新成员状态。";
            case "Agent status transition is not allowed.": return "当前成员状态不允许此操作，请查看最新成员状态。";
            case "A valid bearer token is required.": return "身份凭据无效或已失效，请关闭并重新打开聊天室。";
            case "Administrator authorization is required.": return "此操作需要管理员授权。";
            case "Agent is not active; administrator approval is required.": return "智能体尚未获准访问，需要管理员批准。";
            case "Agent is muted; write operations are not allowed.": return "成员已被禁言，暂不能发送消息或变更任务。";
            case "An agent identity is required.": return "此操作需要智能体身份。";
            case "Local Host required.": return "服务只允许本机访问。";
            case "Cross-origin requests are not allowed.": return "服务拒绝了跨来源请求。";
            case "New registration is closed.": return "新成员登记已关闭。";
            case "Name is already registered.": return "该名称已被登记。";
            case "Server is stopping.": return "服务正在停止。";
            case "Request body is too large.": return "提交内容过大。";
            case "Internal server error.": return "服务内部发生错误，操作结果未能确认。";
            case "Invalid agent id.": return "成员标识无效。";
            case "Invalid agent status.": return "成员状态参数无效。";
            case "open must be a boolean.": return "成员登记开关参数无效。";
        }
        if (error.StartsWith("text must ", StringComparison.Ordinal))
            return "消息内容必须为 1 至 8000 个字符，不能仅含空白或包含空字符。";
        switch (status)
        {
            case 400: return "请求参数或数据格式不符合服务要求。";
            case 401: return "身份认证失败，请重新打开聊天室。";
            case 403: return "服务拒绝访问，请检查当前身份权限。";
            case 404: return "请求的对象或接口不存在。";
            case 405: return "该接口不支持此次请求方式。";
            case 408: return "服务处理请求超时。";
            case 409: return "操作与当前状态冲突，请先查看最新状态。";
            case 413: return "提交内容超过服务允许的大小。";
            case 415: return "服务不支持此次请求的数据格式。";
            case 429: return "请求过于频繁，请稍后手动重试。";
            case 500: return "服务内部发生错误。";
            case 502: return "服务网关返回错误。";
            case 503: return "服务暂时不可用。";
            case 504: return "服务网关响应超时。";
            default: return "服务拒绝或未能完成请求，请根据状态码检查服务。";
        }
    }

    private string DisplayName(string id)
    {
        if (String.IsNullOrEmpty(id)) return "未分配";
        if (id == "admin") return "管理员";
        AgentData agent;
        return agents.TryGetValue(id, out agent) ? agent.Name : id;
    }

    private static string StatusName(string status)
    {
        switch (status)
        {
            case "pending": return "待审批";
            case "active": return "已批准";
            case "paused": return "已禁言";
            case "revoked": return "已撤销";
            default: return status;
        }
    }

    private static string Value(Dictionary<string, object> data, string key)
    {
        object value;
        return data.TryGetValue(key, out value) && value != null ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
    }

    private static long Number(Dictionary<string, object> data, string key)
    {
        object value;
        return data.TryGetValue(key, out value) && value != null ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : 0;
    }

    private static IEnumerable<Dictionary<string, object>> Rows(Dictionary<string, object> data, string key)
    {
        object value;
        if (!data.TryGetValue(key, out value)) yield break;
        var collection = value as System.Collections.IEnumerable;
        if (collection == null) yield break;
        foreach (object item in collection)
        {
            var row = item as Dictionary<string, object>;
            if (row != null) yield return row;
        }
    }

    private static string DateText(string value)
    {
        DateTimeOffset time;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time))
            return time.ToLocalTime().ToString("G", CultureInfo.CurrentUICulture);
        long milliseconds;
        if (Int64.TryParse(value, out milliseconds))
        {
            try { return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(milliseconds).ToLocalTime().ToString("G", CultureInfo.CurrentUICulture); }
            catch (ArgumentOutOfRangeException) { }
        }
        return value;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel) return;
        stopping = true;
        poll.Stop();
        closing.Cancel();
        client.CancelPendingRequests();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stopping = true;
            if (attachmentToolTip != null) attachmentToolTip.Dispose();
            if (auditDialog != null) auditDialog.Dispose();
            if (memberWheelFilter != null) Application.RemoveMessageFilter(memberWheelFilter);
            poll.Dispose();
            closing.Cancel();
            client.Dispose();
            // The cancellation source and gate are retained until their in-flight continuations finish.
        }
        base.Dispose(disposing);
    }

    private sealed class AgentData { public string Id, Name, Status, Model, Activity, ActivityDetail, AvatarHash, AvatarSvg; public bool Online; }
    private sealed class ConversationDraft { public string Text, RecipientId; }
    private sealed class ReplyTarget { public long Id; public string Name, Text; }
    private sealed class Recipient
    {
        public readonly string Id, Label;
        public readonly bool Available;
        public Recipient(string id, string label, bool available) { Id = id; Label = label; Available = available; }
        public override string ToString() { return Label; }
    }

    // One member card with immediate approve/mute/revoke actions; revoked members never reach this control.
    private sealed class MemberRow : Panel
    {
        public readonly string AgentId;
        public Action<string> Perform;
        public Action<string> MentionRequested;
        public Action<string> TimelineRequested;
        private readonly AvatarBadge memberAvatar;
        private readonly Label memberName;
        private readonly Label modelName;
        private readonly Label activityLabel;
        private readonly PillLabel badge;
        private readonly FlowLayoutPanel actions;
        private string status;

        public MemberRow(string agentId)
        {
            AgentId = agentId;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
            Margin = Padding.Empty;
            Height = Dpi(84);
            memberName = new Label { AutoEllipsis = true, UseMnemonic = false, BackColor = Color.White, ForeColor = Color.FromArgb(27, 43, 62), Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
            modelName = new Label { AutoEllipsis = true, UseMnemonic = false, BackColor = Color.White, ForeColor = Color.FromArgb(80, 100, 120), Font = new Font("Microsoft YaHei UI", 8.5F), TextAlign = ContentAlignment.MiddleLeft };
            activityLabel = new Label { AutoEllipsis = true, UseMnemonic = false, BackColor = Color.White, ForeColor = Color.FromArgb(118, 133, 148), Font = new Font("Microsoft YaHei UI", 8F), TextAlign = ContentAlignment.MiddleRight, Visible = false, AccessibleName = "当前状态" };
            memberAvatar = new AvatarBadge { Font = new Font("Microsoft YaHei UI", 8F, FontStyle.Bold) };
            badge = new PillLabel();
            actions = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Color.White, Margin = Padding.Empty, Padding = Padding.Empty };
            EventHandler mention = delegate { Action<string> handler = MentionRequested; if (handler != null) handler(memberName.Text); };
            DoubleClick += mention;
            memberName.DoubleClick += mention;
            modelName.DoubleClick += mention;
            memberAvatar.DoubleClick += mention;
            var memberMenu = new ContextMenuStrip();
            memberMenu.Items.Add("查看该成员发言", null, delegate { Action<string> handler = TimelineRequested; if (handler != null) handler(AgentId); });
            memberMenu.Items.Add("插入 @提及", null, delegate { Action<string> handler = MentionRequested; if (handler != null) handler(memberName.Text); });
            ContextMenuStrip = memberMenu;
            memberName.ContextMenuStrip = memberMenu;
            modelName.ContextMenuStrip = memberMenu;
            memberAvatar.ContextMenuStrip = memberMenu;
            Controls.Add(memberAvatar);
            Controls.Add(memberName);
            Controls.Add(modelName);
            Controls.Add(activityLabel);
            Controls.Add(badge);
            Controls.Add(actions);
            if (HighContrast) ApplySystemPalette(this);
        }

        private string lastSignature;

        public void SetAvatar(string svg)
        {
            memberAvatar.SetAvatar(SvgAvatar.Get(svg, Dpi(24)));
        }

        public void UpdateMember(string name, string agentStatus, string model, bool online, string activity, string detail, bool enabled, string avatarHash, string avatarSvg)
        {
            string signature = name + "\u0001" + agentStatus + "\u0001" + model + "\u0001" + (online ? "1" : "0") + activity + "\u0001" + detail + "\u0001" + (enabled ? "1" : "0") + "\u0001" + avatarHash;
            // Polling runs every 2 seconds; unchanged rows must not re-measure or re-layout.
            if (signature == lastSignature) return;
            lastSignature = signature;
            memberAvatar.Text = String.IsNullOrWhiteSpace(name) ? "?" : StringInfo.GetNextTextElement(name);
            memberAvatar.FillColor = AvatarColor(name);
            memberAvatar.SetAvatar(SvgAvatar.Get(avatarSvg, Dpi(24)));
            memberName.Text = name;
            memberName.AccessibleName = name;
            modelName.Text = String.IsNullOrWhiteSpace(model) ? "未声明模型" : model;
            modelName.AccessibleName = "模型：" + modelName.Text;
            string activityText = "";
            Color activityColor = Color.FromArgb(80, 100, 120);
            if (agentStatus == "active" || agentStatus == "paused")
            {
                switch (activity)
                {
                    case "thinking": activityText = "思考中…"; activityColor = Color.FromArgb(180, 83, 9); break;
                    case "generating": activityText = "生成中…"; activityColor = Color.FromArgb(15, 118, 110); break;
                    case "idle": activityText = "空闲"; break;
                    default:
                        activityText = online ? "空闲" : "离线";
                        activityColor = online ? Color.FromArgb(107, 119, 126) : Color.FromArgb(154, 164, 174);
                        break;
                }
            }
            activityLabel.Text = activityText.TrimEnd('…');
            if ((activity == "thinking" || activity == "generating") && !String.IsNullOrWhiteSpace(detail)) activityText += " · " + detail.Trim();
            activityLabel.Visible = activityText.Length > 0;
            activityLabel.AccessibleName = "当前状态：" + (activityText.Length == 0 ? "未上报" : activityText);
            if (!HighContrast) activityLabel.ForeColor = activityColor;
            AccessibleName = name + " · " + StatusText(agentStatus) + " · " + (activityText.Length == 0 ? "无活动状态" : activityText) + " · " + modelName.Text;
            badge.SetStatus(agentStatus);
            if (status != agentStatus)
            {
                status = agentStatus;
                actions.Controls.Clear();
                if (agentStatus == "pending")
                {
                    AddAction("批准", "active", true, false);
                    AddAction("撤销", "revoked", false, true);
                }
                else if (agentStatus == "active")
                {
                    AddAction("禁言", "paused", false, false);
                    AddAction("撤销", "revoked", false, true);
                }
                else if (agentStatus == "paused")
                {
                    AddAction("解禁", "active", true, false);
                    AddAction("撤销", "revoked", false, true);
                }
            }
            SetEnabled(enabled);
            PerformLayout();
        }

        public void SetEnabled(bool enabled)
        {
            foreach (Control control in actions.Controls) control.Enabled = enabled;
        }

        private void AddAction(string text, string next, bool primary, bool danger)
        {
            var button = new ModernButton(primary, true, danger);
            var font = new Font("Microsoft YaHei UI", 9F);
            button.Name = "AgentAction_" + next + "_" + AgentId;
            button.Text = text;
            button.AccessibleName = text + " " + memberName.Text;
            button.AutoSize = false;
            button.MinimumSize = Size.Empty;
            button.Font = font;
            button.Size = new Size(Math.Max(Dpi(52), TextRenderer.MeasureText(text, font).Width + Dpi(20)), Dpi(28));
            button.Margin = new Padding(Dpi(8), 0, 0, 0);
            button.Cursor = Cursors.Hand;
            button.Click += delegate { Action<string> perform = Perform; if (perform != null) perform(next); };
            actions.Controls.Add(button);
        }

        private static string StatusText(string value)
        {
            switch (value)
            {
                case "pending": return "待审批";
                case "active": return "已批准";
                case "paused": return "已禁言";
                default: return value;
            }
        }

        private int Dpi(int value)
        {
            return (int)Math.Round(value * DeviceDpi / 96.0);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (actions == null || memberName == null || badge == null || modelName == null || activityLabel == null) return;
            int pad = Dpi(10), left = pad + Dpi(30);
            Size actionSize = actions.GetPreferredSize(Size.Empty);
            int actionWidth = Math.Min(actionSize.Width, Math.Max(0, Width - Dpi(88)));
            actions.SetBounds(Width - pad - actionWidth, Dpi(50), actionWidth, actionSize.Height);
            badge.SetBounds(pad, Dpi(64) - badge.Height / 2, badge.Width, badge.Height);
            memberAvatar.SetBounds(pad, Dpi(9), Dpi(24), Dpi(24));
            memberName.SetBounds(left, Dpi(4), Math.Max(1, Width - left - pad), Dpi(22));
            modelName.SetBounds(left, Dpi(25), Math.Max(1, Width - left - pad), Dpi(20));
            int stateLeft = badge.Right + Dpi(6);
            activityLabel.TextAlign = ContentAlignment.MiddleLeft;
            activityLabel.SetBounds(stateLeft, Dpi(53), Math.Max(0, actions.Left - stateLeft), Dpi(22));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            e.Graphics.Clear(Parent == null ? Color.White : Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), Dpi(12)))
            using (var brush = new SolidBrush(HighContrast ? SystemColors.Control : Color.White))
            using (var pen = new Pen(HighContrast ? SystemColors.ControlText : Color.FromArgb(226, 235, 242)))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    private sealed class PillLabel : Label
    {
        private Color fill = Color.FromArgb(238, 242, 246);
        private Color textColor = Color.FromArgb(90, 105, 120);

        public PillLabel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AutoSize = false;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 8F);
            Height = Dpi(20);
            Width = Dpi(48);
        }

        public void SetStatus(string status)
        {
            switch (status)
            {
                case "pending":
                    Text = "待审批";
                    fill = Color.FromArgb(232, 240, 252);
                    textColor = Color.FromArgb(37, 99, 168);
                    break;
                case "active":
                    Text = "已批准";
                    fill = Color.FromArgb(227, 245, 238);
                    textColor = Color.FromArgb(11, 107, 95);
                    break;
                case "paused":
                    Text = "已禁言";
                    fill = Color.FromArgb(255, 243, 224);
                    textColor = Color.FromArgb(154, 82, 0);
                    break;
                default:
                    Text = status;
                    fill = Color.FromArgb(238, 242, 246);
                    textColor = Color.FromArgb(90, 105, 120);
                    break;
            }
            Width = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width + Dpi(16);
            Height = Dpi(20);
            Invalidate();
        }

        private int Dpi(int value)
        {
            return (int)Math.Round(value * DeviceDpi / 96.0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? Color.White : Parent.BackColor);
            if (Width < 3 || Height < 3) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), Height - 1))
            using (var brush = new SolidBrush(HighContrast ? SystemColors.Highlight : fill))
            {
                e.Graphics.FillPath(brush, path);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, HighContrast ? SystemColors.HighlightText : textColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    private static GraphicsPath RoundedPath(Rectangle bounds, int diameter)
    {
        diameter = Math.Max(2, Math.Min(diameter, Math.Min(bounds.Width, bounds.Height)));
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class BufferedPanel : Panel
    {
        public BufferedPanel() { DoubleBuffered = true; }
    }

    private sealed class MemberWheelFilter : IMessageFilter
    {
        private const int WM_MOUSEWHEEL = 0x020A;
        private readonly ChatForm owner;

        public MemberWheelFilter(ChatForm form) { owner = form; }

        public bool PreFilterMessage(ref Message message)
        {
            if (message.Msg != WM_MOUSEWHEEL) return false;
            Panel list = owner.memberList;
            if (list == null || !list.IsHandleCreated || !list.Visible) return false;
            if (!list.RectangleToScreen(list.ClientRectangle).Contains(Cursor.Position)) return false;
            int delta = (short)((message.WParam.ToInt64() >> 16) & 0xFFFF);
            owner.ScrollMembers(delta > 0 ? -owner.Scaled(64) : owner.Scaled(64));
            return true;
        }
    }

    // Slim, flat scrollbar that replaces the native panel scrollbar in the member list.
    private sealed class SlimScrollBar : Control
    {
        private int maximum, large, value, dragOffset;
        private bool dragging, hovered;
        public event EventHandler ValueChanged;

        public SlimScrollBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(245, 248, 251);
            AccessibleRole = AccessibleRole.ScrollBar;
            AccessibleName = "成员列表滚动条";
            TabStop = false;
            Cursor = Cursors.Hand;
        }

        public int Value { get { return value; } }

        public void SetState(int contentHeight, int viewportHeight, int current)
        {
            maximum = Math.Max(0, contentHeight);
            large = Math.Max(1, viewportHeight);
            int limit = Math.Max(0, maximum - large);
            value = Math.Min(Math.Max(0, current), limit);
            bool needed = maximum > large + 1;
            if (Visible != needed) Visible = needed;
            Invalidate();
        }

        private int TrackHeight { get { return Math.Max(0, Height - Dpi(4)); } }

        private int ThumbHeight
        {
            get
            {
                int track = TrackHeight;
                if (track <= 0) return 0;
                if (maximum <= 0) return track;
                int height = (int)Math.Round((double)large / maximum * track);
                return Math.Max(Math.Min(Dpi(28), track), Math.Min(track, height));
            }
        }

        private int ThumbTop
        {
            get
            {
                int limit = maximum - large;
                int travel = Math.Max(0, TrackHeight - ThumbHeight);
                if (limit <= 0 || travel <= 0) return Dpi(2);
                return Dpi(2) + (int)Math.Round((double)value / limit * travel);
            }
        }

        private int Dpi(int amount)
        {
            return (int)Math.Round(amount * DeviceDpi / 96.0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? Color.FromArgb(245, 248, 251) : Parent.BackColor);
            if (Width < 4 || Height < 8) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = Dpi(1);
            var track = new Rectangle(pad, Dpi(2), Width - pad * 2, Height - Dpi(4));
            using (GraphicsPath path = RoundedPath(track, track.Width))
            using (var brush = new SolidBrush(HighContrast ? SystemColors.Window : Color.FromArgb(237, 243, 248)))
            {
                e.Graphics.FillPath(brush, path);
            }
            int thumbHeight = ThumbHeight;
            if (thumbHeight <= 0) return;
            var thumb = new Rectangle(pad, ThumbTop, Width - pad * 2, thumbHeight);
            Color fill = dragging ? Color.FromArgb(133, 156, 175) : hovered ? Color.FromArgb(165, 185, 202) : Color.FromArgb(193, 208, 220);
            if (HighContrast) fill = dragging || hovered ? SystemColors.Highlight : SystemColors.WindowText;
            using (GraphicsPath path = RoundedPath(thumb, thumb.Width))
            using (var brush = new SolidBrush(fill))
            {
                e.Graphics.FillPath(brush, path);
            }
        }

        private void SetValueFromThumbTop(int thumbTop)
        {
            int travel = TrackHeight - ThumbHeight;
            int limit = maximum - large;
            if (travel <= 0 || limit <= 0) return;
            int clamped = Math.Min(Math.Max(Dpi(2), thumbTop), Dpi(2) + travel);
            int next = (int)Math.Round((double)(clamped - Dpi(2)) / travel * limit);
            if (next == value) return;
            value = next;
            EventHandler handler = ValueChanged;
            if (handler != null) handler(this, EventArgs.Empty);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int top = ThumbTop, bottom = top + ThumbHeight;
            if (e.Y >= top && e.Y <= bottom)
            {
                dragging = true;
                dragOffset = e.Y - top;
                Capture = true;
            }
            else
            {
                SetValueFromThumbTop(e.Y - ThumbHeight / 2);
            }
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                SetValueFromThumbTop(e.Y - dragOffset);
                return;
            }
            bool inside = e.Y >= ThumbTop && e.Y <= ThumbTop + ThumbHeight;
            if (inside != hovered) { hovered = inside; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            dragging = false;
            Capture = false;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            Invalidate();
        }
    }

    // Keep the native combo's dropdown, keyboard and accessibility behavior; only
    // replace the collapsed-field paint that otherwise leaves a square native edge.
    private sealed class RecipientComboBox : ComboBox
    {
        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg == 0x0007 || message.Msg == 0x0008 || message.Msg == 0x000A || message.Msg == 0x0047 || message.Msg == 0x031A)
            { Invalidate(); return; }
            if (message.Msg != 0x000F && message.Msg != 0x0318) return; // WM_PAINT / WM_PRINTCLIENT
            if (Width < 3 || Height < 3) return;
            using (Graphics graphics = message.Msg == 0x0318 && message.WParam != IntPtr.Zero ? Graphics.FromHdc(message.WParam) : Graphics.FromHwnd(Handle))
            {
                bool selected = Focused && !DroppedDown;
                Color fill = HighContrast ? SystemColors.Window : BackColor;
                Color text = Enabled ? (HighContrast ? SystemColors.WindowText : ForeColor) : SystemColors.GrayText;
                graphics.Clear(fill);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int inset = Math.Max(2, (int)Math.Round(3.0 * DeviceDpi / 96.0));
                Rectangle field = Rectangle.Inflate(ClientRectangle, -inset, -inset);
                if (selected)
                {
                    fill = SystemColors.Highlight;
                    text = SystemColors.HighlightText;
                    using (GraphicsPath path = RoundedPath(field, Math.Max(4, inset * 3)))
                    using (var brush = new SolidBrush(fill)) graphics.FillPath(brush, path);
                }
                int arrowWidth = Math.Max(16, SystemInformation.VerticalScrollBarWidth);
                Rectangle label = new Rectangle(field.Left + inset, field.Top, Math.Max(0, field.Width - arrowWidth - inset), field.Height);
                TextRenderer.DrawText(graphics, GetItemText(SelectedItem), Font, label, text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                int x = Width - arrowWidth / 2 - inset, y = Height / 2;
                using (var pen = new Pen(text, Math.Max(1F, DeviceDpi / 96F)))
                {
                    graphics.DrawLine(pen, x - inset, y - 1, x, y + inset - 1);
                    graphics.DrawLine(pen, x, y + inset - 1, x + inset, y - 1);
                }
                if (selected && ShowFocusCues) ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(field, -1, -1), text, fill);
            }
        }
        protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnDropDownClosed(EventArgs e) { base.OnDropDownClosed(e); Invalidate(); }
    }


    private sealed class ModernButton : Button
    {
        private readonly bool primary, compact, destructive, quiet;
        private bool hovered, pressed;
        public ModernButton(bool accent) : this(accent, false, false) { }
        public ModernButton(bool accent, bool small, bool danger) : this(accent, small, danger, false) { }
        public ModernButton(bool accent, bool small, bool danger, bool subdued)
        {
            primary = accent;
            compact = small;
            destructive = danger;
            quiet = subdued;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            UseVisualStyleBackColor = false;
            AccessibleRole = AccessibleRole.PushButton;
        }
        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 3 || Height < 3) return;
            e.Graphics.Clear(Parent == null ? Color.White : Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = primary ? Color.FromArgb(6, 120, 111) : Color.White;
            Color border = primary ? fill : Color.FromArgb(214, 226, 235);
            Color text = primary ? Color.White : Color.FromArgb(38, 61, 79);
            if (quiet) { fill = Color.FromArgb(246, 249, 251); border = fill; text = Color.FromArgb(66, 85, 103); }
            if (destructive) { fill = Color.FromArgb(253, 241, 237); border = Color.FromArgb(240, 209, 201); text = Color.FromArgb(176, 58, 46); }
            if (!Enabled)
            {
                fill = quiet ? (Parent == null ? Color.White : Parent.BackColor) : primary ? Color.FromArgb(220, 232, 234) : Color.FromArgb(243, 246, 248);
                border = fill; text = Color.FromArgb(133, 147, 160);
            }
            else if (pressed)
            {
                fill = primary ? Color.FromArgb(10, 124, 114) : destructive ? Color.FromArgb(250, 226, 220) : Color.FromArgb(226, 238, 243);
                border = primary ? fill : destructive ? Color.FromArgb(232, 191, 181) : Color.FromArgb(205, 220, 231);
            }
            else if (hovered)
            {
                fill = primary ? Color.FromArgb(3, 105, 97) : destructive ? Color.FromArgb(252, 234, 229) : Color.FromArgb(240, 247, 250);
                border = primary ? fill : destructive ? Color.FromArgb(236, 199, 190) : Color.FromArgb(195, 213, 226);
            }
            if (HighContrast)
            {
                bool highlight = Enabled && (primary || hovered || pressed);
                fill = highlight ? SystemColors.Highlight : SystemColors.Control;
                border = Enabled ? SystemColors.ControlText : SystemColors.GrayText;
                text = !Enabled ? SystemColors.GrayText : highlight ? SystemColors.HighlightText : SystemColors.ControlText;
            }
            using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), compact ? 10 : 12))
            using (var brush = new SolidBrush(fill))
            using (var pen = new Pen(border))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -5, -5), text, fill);
        }
    }

    private sealed class RoundedListView : ListView
    {
        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Width < 2 || Height < 2) return;
            using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, Width, Height), Math.Max(2, (int)Math.Round(12.0 * DeviceDpi / 96.0))))
            {
                Region previous = Region;
                Region = new Region(path);
                if (previous != null) previous.Dispose();
            }
        }
    }

    private sealed class ShortcutLabel : Label
    {
        public bool ShowKeys;
        protected override void OnPaint(PaintEventArgs e)
        {
            if (!ShowKeys || AutoEllipsis || HighContrast) { base.OnPaint(e); return; }
            int gap = Math.Max(3, DeviceDpi * 5 / 96);
            int height = Math.Min(Height, Font.Height + gap);
            if (height < Font.Height) { base.OnPaint(e); return; }
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;
            int action = TextRenderer.MeasureText(e.Graphics, "发送", Font, Size.Empty, flags).Width;
            int enter = TextRenderer.MeasureText(e.Graphics, "Enter", Font, Size.Empty, flags).Width + 2 * gap;
            int next = TextRenderer.MeasureText(e.Graphics, "Ctrl + Enter", Font, Size.Empty, flags).Width + 2 * gap;
            int single = enter + gap + action, both = single + 4 * gap + next + action;
            if (Width < single) { base.OnPaint(e); return; }
            int x = Width - (Width >= both ? both : single);
            int y = (Height - height) / 2;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var fill = new SolidBrush(Color.FromArgb(246, 249, 251)))
            using (var edge = new Pen(Color.FromArgb(210, 222, 230)))
            for (int i = 0; i < (Width >= both ? 2 : 1); i++)
            {
                var key = new Rectangle(x, y, i == 0 ? enter : next, height - 1);
                using (var path = RoundedPath(key, gap)) { e.Graphics.FillPath(fill, path); e.Graphics.DrawPath(edge, path); }
                TextRenderer.DrawText(e.Graphics, i == 0 ? "Enter" : "Ctrl + Enter", Font, key, ForeColor, flags);
                x = key.Right + gap;
                TextRenderer.DrawText(e.Graphics, i == 0 ? "发送" : "换行", Font, new Rectangle(x, y, action, height), ForeColor, flags);
                x += action + 3 * gap;
            }
        }
    }

    // The native cue banner is unavailable for multiline EDIT controls. Paint in
    // the empty client area only; keep IME, caret and selection in the native edit.
    private sealed class HintBox : TextBox
    {
        private string hint;
        public string Hint { set { if (hint != value) { hint = value; Invalidate(); } } }
        public HintBox(string hint) { this.hint = hint; }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x000F || Focused || TextLength != 0 || !IsHandleCreated) return;
            using (Graphics g = CreateGraphics())
                TextRenderer.DrawText(g, hint, Font, ClientRectangle, HighContrast ? SystemColors.WindowText : Color.FromArgb(86, 105, 124),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                    (Multiline ? TextFormatFlags.Top : TextFormatFlags.VerticalCenter));
        }
    }

    private sealed class InputFrame : Panel
    {
        public InputFrame() { DoubleBuffered = true; ResizeRedraw = true; }
        protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
        protected override void OnLeave(EventArgs e) { base.OnLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (Controls.Count > 0 && Controls[0] is TextBox) Controls[0].Focus();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 3 || Height < 3) return;
            e.Graphics.Clear(Parent == null ? SystemColors.Control : Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), Math.Max(2, (int)Math.Round(12.0 * DeviceDpi / 96.0))))
            using (var brush = new SolidBrush(HighContrast ? SystemColors.Window : BackColor))
            using (var pen = new Pen(HighContrast ? SystemColors.WindowText : ContainsFocus ? Color.FromArgb(0, 131, 124) : Color.FromArgb(197, 211, 223)))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    private sealed class HistoryPanel : Panel
    {
        public HistoryPanel() { DoubleBuffered = true; AccessibleRole = AccessibleRole.Pane; }
        public bool AtBottom { get { return !VerticalScroll.Visible || -AutoScrollPosition.Y + ClientSize.Height >= AutoScrollMinSize.Height - 18; } }
        public void ScrollBody(MouseEventArgs e) { OnMouseWheel(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Controls.Count != 0) return;
            int cardWidth = Math.Min(360, Math.Max(220, ClientSize.Width - 64));
            int cardHeight = 106;
            var card = new Rectangle((ClientSize.Width - cardWidth) / 2, (ClientSize.Height - cardHeight) / 2, cardWidth, cardHeight);
            if (card.Width < 4) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = RoundedPath(card, 14))
            using (var brush = new SolidBrush(HighContrast ? SystemColors.Window : Color.White))
            using (var pen = new Pen(HighContrast ? SystemColors.WindowText : Color.FromArgb(226, 235, 242)))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            }
            using (var titleFont = new Font(Font.FontFamily, 10.5F, FontStyle.Bold))
            {
                TextRenderer.DrawText(e.Graphics, "暂无消息", titleFont, new Rectangle(card.Left, card.Top + 20, card.Width, 24), HighContrast ? SystemColors.WindowText : Color.FromArgb(52, 71, 91), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            TextRenderer.DrawText(e.Graphics, "发送第一条消息，开始本机协作", Font, new Rectangle(card.Left, card.Top + 54, card.Width, 28), HighContrast ? SystemColors.WindowText : Color.FromArgb(137, 148, 160), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        protected override Point ScrollToControl(Control activeControl)
        {
            // A focused message/input must not drag the history back after an explicit append scroll.
            return AutoScrollPosition;
        }
    }

    private sealed class AvatarBadge : Label
    {
        public Color FillColor = Color.Gray;
        private Bitmap avatarImage;
        public AvatarBadge()
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
            BackColor = Color.Transparent;
            ForeColor = Color.White;
        }
        public void SetAvatar(Bitmap image)
        {
            if (ReferenceEquals(avatarImage, image)) return;
            avatarImage = image;
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), Math.Max(2, Math.Min(Width, Height))))
            {
                if (avatarImage != null)
                {
                    e.Graphics.SetClip(path);
                    e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    e.Graphics.DrawImage(avatarImage, new Rectangle(0, 0, Width, Height));
                    e.Graphics.ResetClip();
                    return;
                }
                using (var brush = new SolidBrush(HighContrast ? SystemColors.Highlight : FillColor))
                    e.Graphics.FillPath(brush, path);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, HighContrast ? SystemColors.HighlightText : ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    private sealed class InlineAttachment : Panel
    {
        private static readonly SemaphoreSlim downloads = new SemaphoreSlim(3, 3);
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly SemaphoreSlim mediaGate = new SemaphoreSlim(1, 1);
        private readonly Func<CancellationToken, Task<byte[]>> download;
        private readonly bool image, video, audio;
        private readonly string name;
        private readonly Label status;
        private readonly PictureBox picture;
        private readonly System.Windows.Controls.MediaElement player;
        private System.Windows.Controls.Button videoPlay;
        private System.Windows.Controls.TextBlock videoDuration;
        private bool playing;
        private Panel audioCard;
        private Button audioPlay;
        private TrackBar audioProgress;
        private Label audioTime, audioName;
        private System.Windows.Forms.Timer audioTimer;
        private string file;
        private bool opened, started;

        public InlineAttachment(string name, string contentType, Func<CancellationToken, Task<byte[]>> download, Action save)
        {
            this.name = name;
            this.download = download;
            image = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            video = contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
            audio = contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
            BackColor = Color.Transparent;
            var menu = new ContextMenuStrip();
            menu.Items.Add("保存原文件", null, delegate { save(); });
            ContextMenuStrip = menu;
            bool media = image || video || audio;
            status = new Label { Dock = media ? DockStyle.Bottom : DockStyle.Fill, Height = 24, AutoEllipsis = true, UseMnemonic = false,
                TextAlign = ContentAlignment.MiddleLeft, Text = media ? "正在加载附件…" : name + "　·　右键保存附件", ForeColor = Color.FromArgb(72, 90, 109) };
            Controls.Add(status);
            if (image)
            {
                picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, AccessibleName = "图片 " + name };
                picture.ContextMenuStrip = menu;
                Controls.Add(picture); picture.BringToFront();
            }
            if (audio || video)
            {
                player = new System.Windows.Controls.MediaElement {
                    LoadedBehavior = System.Windows.Controls.MediaState.Manual,
                    UnloadedBehavior = System.Windows.Controls.MediaState.Manual,
                    Stretch = System.Windows.Media.Stretch.Uniform
                };
                player.MediaOpened += delegate {
                    if (IsDisposed || lifetime.IsCancellationRequested) return;
                    if (!playing) { player.Pause(); player.IsMuted = false; }
                    if (videoDuration != null && player.NaturalDuration.HasTimeSpan) videoDuration.Text = player.NaturalDuration.TimeSpan.ToString(@"mm\:ss");
                    UpdateAudioProgress();
                    if (opened) SetPlaybackState(playing ? "正在播放" : "点击播放", !playing, playing, playing);
                };
                player.MediaEnded += delegate { if (!IsDisposed && opened) { player.Stop(); playing = false; if (audioTimer != null) audioTimer.Stop(); UpdateAudioProgress(); if (videoPlay != null) videoPlay.Visibility = System.Windows.Visibility.Visible; if (opened) SetPlaybackState("播放完毕", true, false, false); } };
                player.MediaFailed += delegate(object sender, System.Windows.ExceptionRoutedEventArgs e) {
                    if (!IsDisposed && !lifetime.IsCancellationRequested) { opened = false; playing = false; if (audioTimer != null) audioTimer.Stop(); SetPlaybackState("播放失败：" + e.ErrorException.Message + "；可保存原文件。", false, false, false); }
                };
                System.Windows.UIElement content = player;
                if (video)
                {
                    var grid = new System.Windows.Controls.Grid();
                    grid.Children.Add(player);
                    videoPlay = new System.Windows.Controls.Button { Content = "▶", Width = 48, Height = 48, Opacity = 0.85, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center, IsEnabled = false, ToolTip = "播放视频" };
                    var template = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
                    var circle = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
                    circle.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new System.Windows.CornerRadius(24));
                    circle.SetValue(System.Windows.Controls.Border.BackgroundProperty, System.Windows.Media.Brushes.DimGray);
                    var symbol = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
                    symbol.SetValue(System.Windows.FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
                    symbol.SetValue(System.Windows.FrameworkElement.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
                    circle.AppendChild(symbol);
                    template.VisualTree = circle;
                    videoPlay.Foreground = System.Windows.Media.Brushes.White;
                    videoPlay.Template = template;
                    System.Windows.Automation.AutomationProperties.SetName(videoPlay, "播放视频 " + name);
                    videoPlay.Click += delegate { TogglePlayback(); };
                    grid.Children.Add(videoPlay);
                    videoDuration = new System.Windows.Controls.TextBlock { Foreground = System.Windows.Media.Brushes.White, Background = System.Windows.Media.Brushes.Black, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, VerticalAlignment = System.Windows.VerticalAlignment.Bottom, Margin = new System.Windows.Thickness(4) };
                    grid.Children.Add(videoDuration);
                    var videoMenu = new System.Windows.Controls.ContextMenu();
                    var saveItem = new System.Windows.Controls.MenuItem { Header = "保存原文件" };
                    saveItem.Click += delegate { save(); };
                    videoMenu.Items.Add(saveItem);
                    grid.ContextMenu = videoMenu;
                    grid.Background = System.Windows.Media.Brushes.Transparent;
                    grid.MouseLeftButtonUp += delegate(object sender, System.Windows.Input.MouseButtonEventArgs e) { if (!e.Handled && e.OriginalSource != videoPlay) TogglePlayback(); };
                    content = grid;
                }
                var host = new System.Windows.Forms.Integration.ElementHost { Dock = video ? DockStyle.Fill : DockStyle.None, BackColor = Color.Black, Child = content, AccessibleName = (video ? "视频 " : "音频 ") + name };
                if (video) host.Resize += delegate {
                    if (host.Width <= 0 || host.Height <= 0) return;
                    using (GraphicsPath shape = RoundedPath(new Rectangle(0, 0, host.Width, host.Height), 12)) {
                        Region old = host.Region; host.Region = new Region(shape); if (old != null) old.Dispose();
                    }
                };
                if (!video) host.Size = new Size(1, 1);
                Controls.Add(host);
                if (video) host.BringToFront();
                if (audio)
                {
                    audioCard = new Panel { Dock = DockStyle.Fill, BackColor = Color.WhiteSmoke, ContextMenuStrip = menu };
                    audioPlay = new ModernButton(false, true, false) { Text = "▶", AccessibleName = "播放或暂停音频 " + name, ContextMenuStrip = menu, Enabled = false };
                    audioPlay.Click += delegate { TogglePlayback(); };
                    audioProgress = new TrackBar { Minimum = 0, Maximum = 1000, TickStyle = TickStyle.None, AutoSize = false, Enabled = false, AccessibleName = "音频播放进度 " + name, ContextMenuStrip = menu };
                    audioTime = new Label { Text = "0:00 / 0:00", AutoSize = false, TextAlign = ContentAlignment.MiddleRight, ForeColor = Color.FromArgb(90, 95, 100), ContextMenuStrip = menu };
                    audioName = new Label { Text = name, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(50, 55, 60), ContextMenuStrip = menu };
                    audioProgress.Scroll += delegate { SeekAudio(); };
                    audioCard.Controls.Add(audioPlay);
                    audioCard.Controls.Add(audioProgress);
                    audioCard.Controls.Add(audioTime);
                    audioCard.Controls.Add(audioName);
                    audioCard.Resize += delegate {
                        if (audioCard.Width <= 0 || audioCard.Height <= 0) return;
                        using (GraphicsPath shape = RoundedPath(new Rectangle(0, 0, audioCard.Width, audioCard.Height), 12)) {
                            Region old = audioCard.Region; audioCard.Region = new Region(shape); if (old != null) old.Dispose();
                        }
                        int buttonWidth = Math.Min(42, audioCard.Width);
                        int timeWidth = Math.Min(90, Math.Max(0, audioCard.Width - buttonWidth));
                        audioPlay.SetBounds(0, 0, buttonWidth, audioCard.Height);
                        audioName.SetBounds(buttonWidth, 2, Math.Max(0, audioCard.Width - buttonWidth - 8), Math.Max(0, audioCard.Height / 2 - 2));
                        audioTime.SetBounds(audioCard.Width - timeWidth - 4, audioCard.Height / 2, timeWidth, audioCard.Height - audioCard.Height / 2);
                        audioProgress.SetBounds(buttonWidth, Math.Max(0, audioCard.Height / 2 + (audioCard.Height / 2 - 24) / 2), Math.Max(0, audioCard.Width - buttonWidth - timeWidth - 4), 24);
                    };
                    audioTimer = new System.Windows.Forms.Timer { Interval = 250 };
                    audioTimer.Tick += delegate { UpdateAudioProgress(); };
                    Controls.Add(audioCard); audioCard.BringToFront();
                }
            }
        }

        public Action MediaSizeChanged;
        public Size PreferredMediaSize(int maxWidth, float scale)
        {
            if (!image || picture == null || picture.Image == null) return new Size(maxWidth, (int)((image || video ? 220 : audio ? 78 : 32) * scale));
            double ratio = Math.Min(1.0, Math.Min((double)maxWidth / picture.Image.Width, (300.0 * scale) / picture.Image.Height));
            return new Size(Math.Max(1, (int)Math.Round(picture.Image.Width * ratio)), Math.Max(1, (int)Math.Round(picture.Image.Height * ratio)));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!started && (image || video || audio)) { started = true; LoadAsync(); }
        }

        private async void LoadAsync()
        {
            bool entered = false;
            try
            {
                await downloads.WaitAsync(lifetime.Token); entered = true;
                byte[] bytes = await download(lifetime.Token);
                if (bytes.Length > 10 * 1024 * 1024) throw new InvalidOperationException("附件超过 10 MiB，无法预览。");
                lifetime.Token.ThrowIfCancellationRequested();
                if (image)
                {
                    Image decoded = await Task.Run(delegate { using (var stream = new MemoryStream(bytes)) using (Image source = Image.FromStream(stream)) return new Bitmap(source); });
                    if (IsDisposed || lifetime.IsCancellationRequested) { decoded.Dispose(); return; }
                    picture.Image = decoded;
                    status.Visible = false;
                    AccessibleDescription = "图片预览";
                    if (MediaSizeChanged != null) MediaSizeChanged();
                }
                else
                {
                    string extension = System.IO.Path.GetExtension(name);
                    if (extension.Length > 10 || extension.Length < 2) extension = "";
                    foreach (char c in extension.Substring(Math.Min(1, extension.Length))) if (!Char.IsLetterOrDigit(c)) { extension = ""; break; }
                    string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "chat-media-preview", Guid.NewGuid().ToString("N") + extension);
                    await mediaGate.WaitAsync();
                    try
                    {
                        if (lifetime.IsCancellationRequested) return;
                        file = path;
                        await Task.Run(delegate { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)); File.WriteAllBytes(path, bytes); });
                        if (lifetime.IsCancellationRequested || IsDisposed) return;
                        player.Source = new Uri(path, UriKind.Absolute);
                        opened = true;
                        if (videoPlay != null) videoPlay.IsEnabled = true;
                        player.IsMuted = true; player.Play();
                        SetPlaybackState("点击播放", true, false, false);
                    }
                    finally { mediaGate.Release(); }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!IsDisposed && !lifetime.IsCancellationRequested) { status.Text = "预览失败：" + ex.Message + "；可保存原文件。"; status.Visible = true; } }
            finally { if (entered) downloads.Release(); }
        }

        private void SetPlaybackState(string text, bool canPlay, bool canPause, bool canStop)
        {
            status.Text = text;
            status.Visible = text.StartsWith("播放失败", StringComparison.Ordinal);
            AccessibleDescription = text;
            if (audioPlay != null) { audioPlay.Enabled = opened; audioPlay.Text = playing ? "Ⅱ" : "▶"; }
            if (audioProgress != null) audioProgress.Enabled = opened && player.NaturalDuration.HasTimeSpan && player.NaturalDuration.TimeSpan > TimeSpan.Zero;
            if (videoPlay != null) videoPlay.IsEnabled = opened;
        }

        private static string FormatAudioTime(TimeSpan value)
        {
            if (value < TimeSpan.Zero) value = TimeSpan.Zero;
            return ((int)value.TotalMinutes).ToString() + ":" + value.Seconds.ToString("00");
        }

        private void UpdateAudioProgress()
        {
            if (audioProgress == null || !opened) return;
            try
            {
                TimeSpan duration = player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan : TimeSpan.Zero;
                TimeSpan position = player.Position;
                if (duration > TimeSpan.Zero && position > duration) position = duration;
                audioProgress.Enabled = duration > TimeSpan.Zero;
                if (!audioProgress.Capture) audioProgress.Value = duration > TimeSpan.Zero ? Math.Max(0, Math.Min(audioProgress.Maximum, (int)(position.TotalSeconds / duration.TotalSeconds * audioProgress.Maximum))) : 0;
                audioTime.Text = FormatAudioTime(position) + " / " + FormatAudioTime(duration);
            }
            catch (Exception ex) { AudioPlaybackFailed(ex); }
        }

        private void SeekAudio()
        {
            if (!opened || !player.NaturalDuration.HasTimeSpan) return;
            try
            {
                player.Position = TimeSpan.FromTicks((long)(player.NaturalDuration.TimeSpan.Ticks * ((double)audioProgress.Value / audioProgress.Maximum)));
                UpdateAudioProgress();
            }
            catch (Exception ex) { AudioPlaybackFailed(ex); }
        }

        private void AudioPlaybackFailed(Exception ex)
        {
            opened = false; playing = false;
            if (audioTimer != null) audioTimer.Stop();
            SetPlaybackState("播放失败：" + ex.Message + "；可保存原文件。", false, false, false);
        }

        private void TogglePlayback()
        {
            if (!opened) return;
            try
            {
                if (!playing) { player.IsMuted = false; player.Play(); playing = true; if (audioTimer != null) audioTimer.Start(); }
                else { player.Pause(); playing = false; if (audioTimer != null) audioTimer.Stop(); }
                if (videoPlay != null) videoPlay.Visibility = playing ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
                UpdateAudioProgress();
                if (opened) SetPlaybackState(playing ? "正在播放" : "已暂停", !playing, playing, playing);
            }
            catch (Exception ex) { AudioPlaybackFailed(ex); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lifetime.Cancel();
                if (ContextMenuStrip != null) ContextMenuStrip.Dispose();
                if (audioTimer != null) { audioTimer.Stop(); audioTimer.Dispose(); audioTimer = null; }
                opened = false;
                if (player != null) { player.Close(); player.Source = null; }
                if (picture != null && picture.Image != null) { Image old = picture.Image; picture.Image = null; old.Dispose(); }
                CleanupMediaAsync();
            }
            base.Dispose(disposing);
        }

        private async void CleanupMediaAsync()
        {
            await mediaGate.WaitAsync();
            try
            {
                string path = file;
                await Task.Run(delegate { try { if (path != null && File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } });
            }
            finally { mediaGate.Release(); }
        }
    }

    private static Color AvatarColor(string name)
    {
        int hash = 0;
        foreach (char letter in name) hash = unchecked(hash * 31 + letter);
        Color[] colors = { Color.FromArgb(99, 144, 178), Color.FromArgb(159, 133, 185), Color.FromArgb(185, 143, 96), Color.FromArgb(87, 158, 151), Color.FromArgb(185, 122, 130) };
        return colors[(hash & Int32.MaxValue) % colors.Length];
    }

    // Generate a fixed RTF vocabulary, never accept RTF/HTML or URL targets from a message.
    // One native selection spans all paragraphs, including code and table cells.
    private sealed class MessageDocument
    {
        private readonly StringBuilder output = new StringBuilder(512);
        private readonly bool contrast;
        private readonly int width;
        private static readonly string[] stages = { "【分工】", "【进度】", "【复核】", "【返工】", "【交付】", "【阻塞】", "【停止】" };

        public MessageDocument(int available, bool highContrast)
        {
            contrast = highContrast;
            width = available;
            output.Append(@"{\rtf1\ansi\deff0\uc1{\fonttbl{\f0\fnil\fcharset134 Microsoft YaHei UI;}{\f1\fmodern Consolas;}}{\colortbl;");
            Color[] colors = { Color.FromArgb(31, 47, 64), Color.FromArgb(10, 91, 88), Color.FromArgb(65, 89, 111),
                Color.FromArgb(231, 239, 246), Color.FromArgb(22, 75, 144), Color.FromArgb(159, 55, 25), Color.FromArgb(0, 106, 74) };
            foreach (Color value in colors)
            {
                Color c = contrast ? SystemColors.WindowText : value;
                output.Append(@"\red").Append(c.R).Append(@"\green").Append(c.G).Append(@"\blue").Append(c.B).Append(';');
            }
            output.Append('}');
        }

        private void Literal(string text, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == '\t') output.Append(@"\tab ");
                else if (c > 126 || c < 32) output.Append(@"\u").Append(unchecked((short)c).ToString(CultureInfo.InvariantCulture)).Append('?');
                else
                {
                    if (c == '{' || c == '}' || c == '\\') output.Append('\\');
                    output.Append(c);
                }
            }
        }

        private void Inline(string line, int start)
        {
            int plain = start;
            for (int i = start; i < line.Length; i++)
            {
                bool code = line[i] == '`';
                if (!code && (line[i] != '*' || i + 1 >= line.Length || line[i + 1] != '*')) continue;
                int content = i + (code ? 1 : 2);
                int end = code ? line.IndexOf('`', content) : line.IndexOf("**", content, StringComparison.Ordinal);
                if (end <= content) continue;
                Literal(line, plain, i);
                output.Append(code ? (contrast ? @"{\f1 " : @"{\f1\cf5\highlight4 ") : @"{\b ");
                Literal(line, content, end);
                output.Append('}');
                plain = end + (code ? 1 : 2);
                i = plain - 1;
            }
            Literal(line, plain, line.Length);
        }

        private bool first = true;
        private void Paragraph(string style)
        {
            if (!first) output.Append(@"\par ");
            output.Append(@"\pard\plain\f0\fs19\cf1\sl-305\slmult0\sa12").Append(style).Append(' ');
            first = false;
        }

        private static string[] Cells(string line)
        {
            string s = line.Trim();
            if (s.StartsWith("|", StringComparison.Ordinal)) s = s.Substring(1);
            if (s.EndsWith("|", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1);
            string[] cells = s.Split('|');
            for (int i = 0; i < cells.Length; i++) cells[i] = cells[i].Trim();
            return cells;
        }

        private bool Table(string[] lines, ref int index)
        {
            if (index + 1 >= lines.Length || lines[index].IndexOf('|') < 0 || lines[index + 1].IndexOf('|') < 0) return false;
            string[] divider = Cells(lines[index + 1]);
            if (divider.Length < 2 || divider.Length > 12) return false;
            foreach (string cell in divider)
            {
                string rule = cell.Trim(':');
                if (rule.Length < 3 || rule.Trim('-').Length != 0) return false;
            }
            int headerLength = lines[index].Length;
            string[] header = Cells(lines[index]);
            if (header.Length != divider.Length) return false;
            var rows = new List<string[]> { header };
            int[] widths = new int[header.Length];
            index++;
            while (index + 1 < lines.Length && lines[index + 1].IndexOf('|') >= 0)
            {
                var row = Cells(lines[index + 1]);
                if (row.Length != header.Length) break;
                rows.Add(row);
                index++;
            }
            foreach (var row in rows)
                for (int j = 0; j < row.Length; j++)
                {
                    int length = 20;
                    foreach (char c in row[j]) length += c > 127 || c == '\t' ? 18 : 12;
                    widths[j] = Math.Max(widths[j], length);
                }
            int total = 0;
            var tabs = new StringBuilder();
            foreach (int col in widths) { total += col; tabs.Append(@"\tx").Append(total * 15); }
            // Wide rows become stacked key/value pairs rather than clipping or scrolling sideways.
            // Limit repeated labels when an unusually long header has many data rows.
            bool stacked = total > width && rows.Count > 1 && (long)headerLength * rows.Count <= 24000;
            string stops = tabs.ToString();
            foreach (var row in rows)
            {
                if (stacked && row == header) continue;
                if (!stacked) Paragraph(stops + (row == header ? @"\sb64\cf2\b" : ""));
                for (int j = 0; j < row.Length; j++)
                {
                    if (stacked)
                    {
                        Paragraph(j == 0 ? @"\sb80" : "");
                        output.Append(@"{\cf2\b "); Inline(header[j], 0); output.Append("}\\u-230? ");
                    }
                    else if (j > 0) output.Append(@"\tab ");
                    Inline(row[j], 0);
                }
            }
            return true;
        }

        public string Build(string text, bool report)
        {
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            string fence = null;
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i], line = raw.TrimStart();
                if (fence != null)
                {
                    if (line.TrimEnd() == fence) { fence = null; continue; }
                    Paragraph(contrast ? @"\li120\sa0\f1" : @"\li120\sa0\f1\cf5\highlight4");
                    Literal(raw, 0, raw.Length);
                    continue;
                }
                if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
                {
                    int n = 3;
                    while (n < line.Length && line[n] == line[0]) n++;
                    // An inline triple-backtick span is not a block opener. A trailing
                    // unmatched fence must not turn the entire message into a blank bubble.
                    if (i + 1 < lines.Length && line.IndexOf(line[0], n) < 0)
                    {
                        fence = line.Substring(0, n);
                        continue;
                    }
                    Paragraph(contrast ? @"\f1" : @"\f1\cf5\highlight4");
                    Literal(raw, 0, raw.Length);
                    continue;
                }
                if (Table(lines, ref i)) continue;
                int hashes = 0;
                while (hashes < line.Length && line[hashes] == '#') hashes++;
                int digits = 0;
                while (digits < line.Length && Char.IsDigit(line[digits])) digits++;
                bool numbered = digits > 0 && digits <= 9 && digits + 1 < line.Length && (line[digits] == '.' || line[digits] == ')') && Char.IsWhiteSpace(line[digits + 1]);
                if (hashes > 0 && hashes <= 6 && hashes < line.Length && Char.IsWhiteSpace(line[hashes]))
                {
                    Paragraph(@"\b\sb48\sa24" + (hashes == 1 ? @"\fs27\sl-420" : hashes == 2 ? @"\fs24\sl-390" : @"\fs22\sl-360"));
                    Inline(line, hashes + 1);
                }
                else if (numbered || (line.Length >= 2 && "-*+".IndexOf(line[0]) >= 0 && Char.IsWhiteSpace(line[1])))
                {
                    int indent = (numbered ? 340 : 240) + Math.Min(8, raw.Length - line.Length) * 90;
                    Paragraph(@"\li" + indent + @"\fi-" + (numbered ? 340 : 240) + @"\tx" + indent);
                    if (numbered) Literal(line, 0, digits + 1); else output.Append(@"{\cf2\bullet}");
                    output.Append(@"\tab ");
                    Inline(line, numbered ? digits + 2 : 2);
                }
                else if (line.StartsWith(">", StringComparison.Ordinal))
                {
                    Paragraph(@"\li270\fi-180\cf3");
                    output.Append(@"{\b\cf2\u8220?} ");
                    Inline(line, line.Length > 1 && line[1] == ' ' ? 2 : 1);
                }
                else
                {
                    // RichEdit can apply a blank paragraph's reduced leading to the following text.
                    Paragraph(line.Length == 0 ? @"\sa0" : "");
                    int start = 0;
                    if (report && i == 0)
                    {
                        foreach (string stage in stages)
                        {
                            if (!raw.StartsWith(stage, StringComparison.Ordinal)) continue;
                            output.Append(@"{\b\fs20\cf").Append(stage == "【交付】" ? 7 : stage == "【返工】" || stage == "【阻塞】" ? 6 : 5).Append(' ');
                            Literal(stage, 0, stage.Length); output.Append("} "); start = stage.Length; break;
                        }
                    }
                    Inline(raw, start);
                }
            }
            return output.Append('}').ToString();
        }
    }

    private sealed class MessageBody : RichTextBox
    {
        public int ContentHeight;
        public MessageBody()
        {
            DetectUrls = false;
            ReadOnly = true;
            BorderStyle = BorderStyle.None;
            ScrollBars = RichTextBoxScrollBars.None;
            ShortcutsEnabled = true;
            HideSelection = false;
            ContentsResized += delegate(object s, ContentsResizedEventArgs e) { ContentHeight = e.NewRectangle.Height; };
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (ScrollBars != RichTextBoxScrollBars.None) base.OnMouseWheel(e);
            else if (Parent != null && Parent.Parent != null)
            {
                var history = Parent.Parent.Parent as HistoryPanel;
                if (history != null) history.ScrollBody(e);
            }
        }
    }

    private sealed class MessageRow : Panel
    {
        private readonly Label timestamp, sender;
        private readonly AvatarBadge avatar;
        private readonly BubblePanel bubble;
        private readonly MessageBody body;
        private readonly Button fold;
        private readonly bool report;
        private bool expanded, documentReady, documentContrast;
        private int documentWidth;
        private readonly List<InlineAttachment> attachments = new List<InlineAttachment>();
        private readonly bool own;
        private readonly Font messageFont;
        private readonly string agentId;
        private readonly long messageId;
        private readonly string senderName;
        private readonly string messageText;
        private string avatarSvg;
        private int lastWidth = -1;

        public string AgentId { get { return agentId; } }
        public long Id { get { return messageId; } }
        public string SenderName { get { return senderName; } }
        public string MessageText { get { return messageText; } }
        public bool Edited { get; private set; }
        public bool Expanded { get { return expanded; } }
        public bool SelectingText { get { return body.Focused && body.SelectionLength > 0; } }
        public void Expand() { if (!expanded && fold.Visible) fold.PerformClick(); }
        public Action<MessageRow> ReplyRequested;
        public Action<MessageRow> DeleteRequested;
        public Action<MessageRow> EditRequested;
        public Action<MessageRow> PinRequested;

        public void UpdateAvatar(string id, string svg)
        {
            if (id != agentId || svg == avatarSvg) return;
            avatarSvg = svg;
            if (lastAvatarSize > 0) avatar.SetAvatar(SvgAvatar.Get(avatarSvg, lastAvatarSize));
        }

        private int lastAvatarSize;

        public MessageRow(long id, string name, string route, string time, string text, bool admin, bool directed, bool reply, Font uiFont, string agentId, string avatarSvg, bool report)
        {
            DoubleBuffered = true;
            own = admin;
            this.agentId = agentId;
            this.messageId = id;
            this.senderName = name;
            this.messageText = text;
            this.avatarSvg = avatarSvg;
            Font = uiFont;
            Margin = Padding.Empty;
            Name = "Message_" + id;
            AccessibleName = name + " · " + route + " · " + text;
            this.report = report;
            Edited = route.EndsWith(" · 已编辑", StringComparison.Ordinal);
            timestamp = new Label { Text = route + "   ·   #" + id + "   " + time, UseMnemonic = false, AutoEllipsis = true, ForeColor = route.Contains(" · @ ") ? Color.FromArgb(24, 92, 174) : Color.FromArgb(80, 99, 118), TextAlign = own ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft };
            sender = new Label { Text = name, UseMnemonic = false, Font = new Font(uiFont.FontFamily, 9F, FontStyle.Bold), ForeColor = Color.FromArgb(28, 54, 72), AutoEllipsis = true, TextAlign = own ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft };
            string initial = String.IsNullOrWhiteSpace(name) ? "?" : StringInfo.GetNextTextElement(name);
            avatar = new AvatarBadge { Text = own ? "我" : initial, FillColor = own ? Color.FromArgb(0, 139, 132) : AvatarColor(name), Font = new Font(uiFont.FontFamily, 10F, FontStyle.Bold) };
            Color bubbleColor = directed && reply ? Color.FromArgb(255, 235, 204) : directed ? (own ? Color.FromArgb(218, 232, 251) : Color.FromArgb(242, 229, 250)) : (own ? Color.FromArgb(213, 241, 233) : Color.White);
            // Retain the normal colors so leaving high contrast restores this existing row.
            bubble = new BubblePanel(bubbleColor);
            messageFont = new Font(uiFont.FontFamily, 9.5F);
            body = new MessageBody { Name = "MessageText_" + id, AccessibleName = AccessibleName, BackColor = bubbleColor, ForeColor = Color.FromArgb(31, 47, 64), Font = messageFont, TabStop = true };
            fold = Identify(new ModernButton(false, true, false), "FoldMessage_" + id, "展开全文");
            fold.Visible = false;
            fold.Cursor = Cursors.Hand;
            fold.Click += delegate
            {
                expanded = !expanded;
                lastWidth = -1;
                var form = FindForm() as ChatForm;
                if (form != null) form.ToggleMessage(this);
            };
            bubble.Controls.Add(body);
            Controls.AddRange(new Control[] { timestamp, sender, avatar, bubble, fold });
            var actions = new ContextMenuStrip();
            actions.Items.Add("回复此消息", null, delegate { Action<MessageRow> handler = ReplyRequested; if (handler != null) handler(this); });
            var copySelection = actions.Items.Add("复制选中内容", null, delegate { if (body.SelectionLength > 0) body.Copy(); });
            actions.Opening += delegate { copySelection.Enabled = body.SelectionLength > 0; };
            actions.Items.Add("复制消息原文", null, delegate { if (messageText.Length != 0) try { Clipboard.SetText(messageText); } catch (ExternalException) { System.Media.SystemSounds.Beep.Play(); } });
            actions.Items.Add("编辑消息…", null, delegate { Action<MessageRow> handler = EditRequested; if (handler != null) handler(this); });
            actions.Items.Add("置顶消息", null, delegate { Action<MessageRow> handler = PinRequested; if (handler != null) handler(this); });
            actions.Items.Add(new ToolStripSeparator());
            actions.Items.Add("删除消息", null, delegate { Action<MessageRow> handler = DeleteRequested; if (handler != null) handler(this); });
            ContextMenuStrip = actions;
            body.ContextMenuStrip = actions;
            bubble.ContextMenuStrip = actions;
            sender.ContextMenuStrip = actions;
            avatar.ContextMenuStrip = actions;
            timestamp.ContextMenuStrip = actions;
            if (HighContrast) ApplySystemPalette(this);
        }

        public void AddAttachment(string name, string contentType, Func<CancellationToken, Task<byte[]>> download, Action save)
        {
            var attachment = new InlineAttachment(name, contentType, download, save);
            attachment.MediaSizeChanged = delegate { lastWidth = -1; ChatForm form = FindForm() as ChatForm; if (form != null) form.QueueMessageLayout(); };
            attachments.Add(attachment);
            Controls.Add(attachment);
            if (HighContrast) ApplySystemPalette(attachment);
        }

        public void SetRowWidth(int width, float scale)
        {
            bool contrast = HighContrast;
            if (lastWidth == width && documentContrast == contrast) return;
            Width = width;
            int avatarSize = (int)(24 * scale), edge = (int)(12 * scale), gap = (int)(6 * scale);
            if (avatarSize != lastAvatarSize) avatar.SetAvatar(SvgAvatar.Get(avatarSvg, avatarSize));
            lastAvatarSize = avatarSize;
            int padV = (int)(4 * scale), pad = (int)(9 * scale);
            int maxBody = Math.Max(110, width - 2 * (edge + avatarSize + gap + pad));
            int attachmentWidth = Math.Min(maxBody, (int)(320 * scale));
            bool hasText = messageText.Length != 0;
            int bodyWidth = maxBody, bodyHeight = 0, foldHeight = 0;
            if (hasText)
            {
                bool table = messageText.IndexOf('|') >= 0;
                if (!table && messageText.Length < 140 && messageText.IndexOfAny(new char[] { '\r', '\n', '\t' }) < 0)
                {
                    Size size = TextRenderer.MeasureText(messageText, messageFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    bodyWidth = Math.Min(maxBody, Math.Max((int)(28 * scale), size.Width + (int)(6 * scale)));
                }
                body.Width = bodyWidth;
                if (!documentReady || contrast != documentContrast || (table && documentWidth != bodyWidth))
                {
                    int start = body.SelectionStart, count = body.SelectionLength;
                    body.Rtf = new MessageDocument((int)(bodyWidth / scale), contrast).Build(messageText, report);
                    body.Select(start, count);
                    documentReady = true;
                    documentWidth = bodyWidth;
                }
                int natural = Math.Max(messageFont.Height + 2, body.ContentHeight + (int)(3 * scale));
                bool longText = natural > (int)((report ? 158 : 224) * scale);
                bodyHeight = Math.Min(natural, (int)(2000 * scale));
                if (longText && !expanded)
                {
                    int preview = (int)((report ? 108 : 168) * scale);
                    int index = body.GetCharIndexFromPosition(new Point(0, preview));
                    int lineY = body.GetPositionFromCharIndex(index).Y;
                    bodyHeight = lineY > preview / 2 && lineY <= preview ? lineY : preview;
                }
                var bars = expanded && natural > bodyHeight ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.None;
                if (body.ScrollBars != bars)
                {
                    int start = body.SelectionStart, count = body.SelectionLength;
                    body.ScrollBars = bars;
                    body.Select(start, count);
                }
                fold.Visible = longText;
                if (longText)
                {
                    foldHeight = (int)(34 * scale);
                    fold.Text = expanded ? "收起全文" : "展开全文";
                    fold.AccessibleName = fold.Text;
                }
            }
            documentContrast = contrast;
            lastWidth = width;
            int bubbleWidth = bodyWidth + 2 * pad, bubbleHeight = hasText ? bodyHeight + padV * 2 : 0;
            int top = 0, nameHeight = (int)(21 * scale);
            int avatarX = own ? width - edge - avatarSize : edge;
            int bubbleX = own ? avatarX - gap - bubbleWidth : avatarX + avatarSize + gap;
            int mediaX = own ? avatarX - gap - attachmentWidth : avatarX + avatarSize + gap;
            int nameWidth = Math.Min(width / 3, TextRenderer.MeasureText(sender.Text, sender.Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width + 2);
            int nameX = own ? avatarX - gap - nameWidth : bubbleX;
            timestamp.SetBounds(own ? edge : nameX + nameWidth + gap, top, Math.Max(1, width - 2 * edge - avatarSize - 2 * gap - nameWidth), nameHeight);
            avatar.SetBounds(avatarX, top + nameHeight, avatarSize, avatarSize);
            sender.SetBounds(nameX, top, nameWidth, nameHeight);
            bubble.Visible = hasText;
            bubble.SetBounds(bubbleX, top + nameHeight, bubbleWidth, bubbleHeight);
            body.SetBounds(pad, padV, bodyWidth, bodyHeight);
            if (foldHeight > 0) fold.SetBounds(own ? avatarX - gap - (int)(100 * scale) : bubbleX, nameHeight + bubbleHeight + 3, (int)(100 * scale), foldHeight - 4);
            int attachmentY = nameHeight + bubbleHeight + foldHeight + (hasText && attachments.Count > 0 ? gap : 0);
            foreach (InlineAttachment attachment in attachments)
            {
                Size size = attachment.PreferredMediaSize(attachmentWidth, scale);
                int h = size.Height;
                attachment.SetBounds(own ? avatarX - gap - size.Width : mediaX, attachmentY, size.Width, h);
                attachmentY += h + gap;
            }
            Height = Math.Max(nameHeight + avatarSize, attachmentY) + (int)(5 * scale);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { messageFont.Dispose(); avatar.Font.Dispose(); sender.Font.Dispose(); if (ContextMenuStrip != null) ContextMenuStrip.Dispose(); }
            base.Dispose(disposing);
        }
    }

    private sealed class BubblePanel : Panel
    {
        private readonly Color fill;
        public BubblePanel(Color color) { fill = color; DoubleBuffered = true; }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 2 || Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = Math.Min(Math.Min(bounds.Width, bounds.Height), (int)Math.Round(18 * DeviceDpi / 96.0));
            using (var path = new GraphicsPath())
            using (var brush = new SolidBrush(HighContrast ? SystemColors.Window : fill))
            {
                path.AddArc(bounds.Left, bounds.Top, radius, radius, 180, 90);
                path.AddArc(bounds.Right - radius, bounds.Top, radius, radius, 270, 90);
                path.AddArc(bounds.Right - radius, bounds.Bottom - radius, radius, radius, 0, 90);
                path.AddArc(bounds.Left, bounds.Bottom - radius, radius, radius, 90, 90);
                path.CloseFigure();
                e.Graphics.FillPath(brush, path);
                using (var pen = new Pen(HighContrast ? SystemColors.WindowText : Color.FromArgb(26, 42, 73, 98))) e.Graphics.DrawPath(pen, path);
            }
        }
    }
}
