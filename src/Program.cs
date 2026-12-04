using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace DotWidget
{
    public sealed class Options
    {
        public bool Demo;
        public bool Test;
        internal bool TestInline;
        internal Func<string, UsageSnapshot> ReadUsage = UsageReader.Read;
        internal Func<string, RecoverySnapshot> ReadRecovery = RecoveryReader.Read;
        internal Func<bool, SystemSnapshot> ReadSystem;
        public bool AllProjects;
        internal bool Taskbar, OpenTaskbar;
        public string Workspace;
        internal string UtilitySettingsPath;
        internal string CatalogHome = ActivityReader.CodexHome();
        public string Session = "";
        public string Events = "";
        public string Sessions;
        internal StartupRegistration Startup = new StartupRegistration();
        internal Func<Uri, bool> CodexLauncher = CodexLink.Open;
        public Options(string[] args)
        {
            var location = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            Workspace = location.Name == "bin" ? location.Parent.FullName : location.FullName;
            var workspaceSelected = false;
            var allProjectsRequested = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--demo") Demo = true;
                else if (args[i] == "--live") Demo = false;
                else if (args[i] == "--all-projects") allProjectsRequested = true;
                else if (args[i] == "--self-test") Test = true;
                else if (args[i] == "--self-test-inline") TestInline = true;
                else if (args[i] == "--taskbar") Taskbar = true;
                else if (args[i] == "--taskbar-open") { Taskbar = true; OpenTaskbar = true; }
                else if (args[i] == "--workspace" && i + 1 < args.Length) { Workspace = Path.GetFullPath(args[++i]); workspaceSelected = true; }
                else if (args[i] == "--session" && i + 1 < args.Length) Session = args[++i];
                else if (args[i] == "--events" && i + 1 < args.Length) Events = Path.GetFullPath(args[++i]);
                else if (args[i] == "--sessions-dir" && i + 1 < args.Length) Sessions = Path.GetFullPath(args[++i]);
                else throw new ArgumentException("Unknown or incomplete argument: " + args[i]);
            }
            AllProjects = Session == "" && Events == "" && (allProjectsRequested || !workspaceSelected);
            UtilitySettingsPath = workspaceSelected ? Path.Combine(Workspace, Product.DataDirectory, "utility.json") :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DotWidget", "utility.json");
        }
    }
    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                // This single-executable build does not set a WPF target framework in an app config.
                AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
                var options = new Options(args);
                if (options.TestInline) return SelfTests.RunInline();
                if (options.Test) return SelfTests.Run();
                bool created;
                var instance = options.Taskbar ? TaskbarBridge.Instance : @"Local\DotWidget.AgentWidget";
                using (var mutex = new Mutex(true, instance, out created))
                using (var wake = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Show"))
                {
                    if (!created)
                    {
                        if (!options.Taskbar || options.OpenTaskbar) wake.Set();
                        return 0;
                    }
                    var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    using (var bridge = options.Taskbar ? new TaskbarBridge() : null)
                    {
                        var widget = new Widget(options, wake, bridge);
                        if (options.Taskbar)
                        {
                            app.MainWindow = widget.Window;
                            if (options.OpenTaskbar) wake.Set();
                            app.Run();
                        }
                        else app.Run(widget.Window);
                        GC.KeepAlive(widget);
                    }
                    mutex.ReleaseMutex();
                }
                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dot-error.log"), ex.ToString()); } catch (IOException) { }
                MessageBox.Show(Product.Name + " could not start.\n\n" + ex.Message, Product.Name, MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }
    }

    public sealed class Widget
    {
        public readonly Window Window;
        private readonly Options options;
        private readonly EventWaitHandle wake;
        private readonly TaskbarBridge bridge;
        private readonly ActivityReader reader;
        private readonly UtilityPanel utility;
        private readonly ChatCatalog catalog;
        private readonly DemoFeed demo = new DemoFeed();
        private readonly ObservableCollection<Agent> agents = new ObservableCollection<Agent>();
        private readonly AgentTree tree = new AgentTree();
        private readonly AgentTree catalogTree = new AgentTree();
        private List<ChatSummary> displayedCatalog;
        private readonly AgentTree activeCatalog = new AgentTree();
        private readonly ChatPillState pillState = new ChatPillState();
        private Snapshot catalogSnapshot;
        private UtilityView pillDestination;
        private UtilityNotice pillNotice;
        private string pillChat;
        private bool pageOpen;
        internal AgentGraphWindow Workflow { get { return graph; } }
        private UIElement overviewReturnFocus;
        private PillRoute pendingExpansionRoute;
        private bool displayPlacementPending;
        private UIElement activityBackFocus;
        private string settingsAgent;
        private string openAgentAfterPoll;
        private string pendingChatFocus;
        private double catalogOffset;
        private string openedTarget;
        private bool UsesOverview { get { return options.AllProjects && !preview; } }
        private double ExpandedWidth { get { return UsesOverview ? 384 : 380; } }
        private double ExpandedHeight { get { return UsesOverview ? 410 : 484; } }
        private bool activeOnly = true;
        private string selectedChat;
        private AgentGraphWindow graph;
        private string graphChatId;
        private Snapshot graphSnapshot;
        private readonly DispatcherTimer timer;
        private DispatcherTimer taskbarInputTimer;
        private RegisteredWaitHandle taskbarWake;
        private RegisteredWaitHandle taskbarRouteWake;
        private readonly Dictionary<int, PillRoute> publishedRoutes = new Dictionary<int, PillRoute>();
        private readonly Queue<int> routeRevisions = new Queue<int>();
        private sealed class PillRoute
        {
            internal UtilityNotice Notice;
            internal ActiveChatEntry Entry;
            internal UtilityView Destination;
            internal string Identity, Chat;
        }
        private bool pointerWasDown;
        private bool pendingTaskbarDismiss;
        private DateTime? taskbarDismissAfter;
        private readonly Forms.NotifyIcon tray;
        private readonly Drawing.Icon trayIcon;
        private Snapshot current = new Snapshot();
        private bool preview;
        private bool collapsed;
        private bool polling;
        private bool closing;
        private bool animating;
        private bool expandRequested;
        private bool gentleMotion = true;
        private int corner = 3;
        private const int DefaultPanelOffset = 8;
        private int panelHorizontalOffset;
        private int panelTaskbarGap;
        private int tick;
        private int generation;
        private string detailId;
        private Point dragStart;
        private bool dragMoved;

        private T Find<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private void Text(string name, string value) { Find<TextBlock>(name).Text = value; }
        private void Click(string name, Action action) { Find<Button>(name).Click += delegate { action(); }; }
        private void Visible(string name, bool visible) { Find<FrameworkElement>(name).Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }

        public Widget(Options settings, EventWaitHandle signal) : this(settings, signal, null) { }

        internal Widget(Options settings, EventWaitHandle signal, TaskbarBridge bridge)
        {
            options = settings; wake = signal; preview = settings.Demo;
            this.bridge = bridge;
            reader = new ActivityReader(options.Workspace, options.Session, options.Events, options.Sessions);
            if (options.AllProjects) catalog = new ChatCatalog(options.CatalogHome, options.Sessions);
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DotWidget.Widget.xaml")) Window = (Window)XamlReader.Load(stream);
            Window.Width = ExpandedWidth;
            Window.Height = ExpandedHeight;
            if (UsesOverview)
            {
                Find<Border>("Surface").Background = Palette.Color("#F8202123");
                Find<Border>("Surface").BorderBrush = Palette.Color("#454850");
                Window.Foreground = Palette.Color("#EEF0F4");
            }
            utility = new UtilityPanel(Window, options.UtilitySettingsPath, options.ReadUsage, options.ReadRecovery, options.ReadSystem, delegate
            {
                if (catalogSnapshot != null) UpdateCatalogPill(catalogSnapshot);
            });
            Click("OverviewSettings", ShowSettings);
            Click("OverviewCollapse", ToggleCollapsed);
            Click("OverviewFocus", () => RoutePill());
            Click("PageBack", BackPage);
            Click("PageClose", ClosePage);
            Click("ActivityChatsTab", delegate { activeOnly = true; ReturnToChats(); });
            Click("ActivityAgentsTab", ShowAgentTree);
            Click("ActivityGraphTab", OpenGraph);
            Find<ItemsControl>("OverviewRows").AddHandler(Button.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs e)
            {
                var button = e.OriginalSource as Button;
                if (button == null || !(button.Tag is UtilityView)) return;
                var view = (UtilityView)button.Tag;
                SelectUtility(view);
                if (view == UtilityView.Activity && selectedChat != null) ReturnToChats();
            }));
            UpdateUtilityLayout();
            LoadPreferences();
            Click("IdleActivity", () => SetIdleMetric(UtilityView.Activity));
            Click("IdleSystem", () => SetIdleMetric(UtilityView.System));
            Click("IdleUsage", () => SetIdleMetric(UtilityView.Usage));
            foreach (var name in new[] { "PillSpinner", "PanelSpinner", "OverviewSpinner" })
            {
                var spinner = Find<FrameworkElement>(name);
                spinner.IsVisibleChanged += delegate { RefreshSpinner(spinner); };
            }
            Find<TreeView>("AgentTreeView").ItemsSource = tree.Roots;
            Find<TreeView>("AgentTreeView").AddHandler(Button.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs e)
            {
                var button = e.OriginalSource as Button;
                if (button != null && button.Tag is Agent) OpenDetail(((Agent)button.Tag).Id);
                var chat = button == null ? null : button.Tag as ChatSummary;
                if (chat == null) return;
                if ((string)button.CommandParameter == "codex") OpenInCodex(chat.Id);
                else
                {
                    var scroll = TreeScroll(Find<TreeView>("AgentTreeView"));
                    catalogOffset = scroll == null ? 0 : scroll.VerticalOffset;
                    pendingChatFocus = chat.Id;
                    SelectChat(chat.Id);
                }
            }));
            Click("CollapseButton", ToggleCollapsed);
            Click("ExpandButton", delegate { if (!dragMoved) OpenFromPill(); });
            Click("SettingsButton", ShowSettings);
            Click("SourceButton", ReturnToChats);
            Click("GraphButton", OpenGraph);
            Click("FilesButton", delegate { OpenGraph(); if (graph != null) graph.ShowFiles(); });
            Click("DetailCodexButton", delegate { if (CodexLink.ForChat(selectedChat) != null) OpenInCodex(selectedChat); });
            Click("ChatCodexButton", delegate { if (CodexLink.ForChat(selectedChat) != null) OpenInCodex(selectedChat); });
            Click("AllChatsButton", delegate { activeOnly = false; RefreshCatalog(current); });
            Click("ActiveChatsButton", delegate { activeOnly = true; RefreshCatalog(current); });
            Click("SettingsBackButton", LeaveSettings);
            Click("BackButton", Back);
            Click("QuitButton", Quit);
            Click("TopLeftButton", delegate { corner = 0; PlaceCorner(); SavePreferences(); });
            Click("TopRightButton", delegate { corner = 1; PlaceCorner(); SavePreferences(); });
            Click("BottomLeftButton", delegate { corner = 2; PlaceCorner(); SavePreferences(); });
            Click("BottomRightButton", delegate { corner = 3; PlaceCorner(); SavePreferences(); });
            Find<CheckBox>("TopmostCheck").IsChecked = Window.Topmost;
            Find<CheckBox>("MotionCheck").IsChecked = gentleMotion;
            Find<CheckBox>("TopmostCheck").Click += delegate { Window.Topmost = Find<CheckBox>("TopmostCheck").IsChecked == true; SavePreferences(); };
            Find<CheckBox>("MotionCheck").Click += delegate
            {
                gentleMotion = Find<CheckBox>("MotionCheck").IsChecked == true;
                if (graph != null) graph.GentleMotion = gentleMotion;
                RefreshSpinner(Find<FrameworkElement>("PillSpinner"));
                RefreshSpinner(Find<FrameworkElement>("PanelSpinner"));
                RefreshSpinner(Find<FrameworkElement>("OverviewSpinner"));
                if (bridge != null)
                {
                    if (catalogSnapshot == null) bridge.SetAnimations(AnimateActivity);
                    else UpdateCatalogPill(catalogSnapshot);
                }
                SavePreferences();
            };
            Find<CheckBox>("StartupCheck").Click += delegate
            {
                var enabled = Find<CheckBox>("StartupCheck").IsChecked == true;
                RefreshStartupSetting(options.Startup.SetEnabled(enabled));
            };
            if (options.Taskbar)
            {
                Find<Grid>("DragHeader").Cursor = Cursors.Arrow;
                Find<Button>("CollapseButton").ToolTip = "Close taskbar panel (Esc)";
                System.Windows.Automation.AutomationProperties.SetName(Find<Button>("CollapseButton"), "Close taskbar panel");
                Visible("CornerSettings", false);
                Visible("StartupCheck", false);
                Visible("TaskbarPositionSettings", true);
                LoadTaskbarPosition();
                Click("ApplyPanelPosition", ApplyTaskbarPosition);
                Click("ResetPanelPosition", delegate
                {
                    Find<Slider>("PanelHorizontalOffset").Value = DefaultPanelOffset;
                    Find<Slider>("PanelTaskbarGap").Value = DefaultPanelOffset;
                    ApplyTaskbarPosition();
                });
                Window.ShowActivated = true;
                taskbarInputTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                taskbarInputTimer.Tick += delegate { CheckTaskbarOutsideClick(); };
                Window.Deactivated += delegate
                {
                    if (graph != null || utility.DialogOpen || closing || !Window.IsVisible) return;
                    if (pendingTaskbarDismiss || (IsTaskbarPoint(Forms.Cursor.Position) && MouseButtonDown(1)))
                        pendingTaskbarDismiss = true;
                    else HideTaskbarPanel();
                };
            }
            else
            {
                Find<Grid>("DragHeader").MouseLeftButtonDown += HeaderDrag;
                Find<Grid>("OverviewHeader").MouseLeftButtonDown += HeaderDrag;
                Find<DockPanel>("PageChrome").MouseLeftButtonDown += HeaderDrag;
            }
            var pill = Find<Button>("ExpandButton");
            pill.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) { dragStart = e.GetPosition(Window); dragMoved = false; };
            pill.PreviewMouseMove += delegate(object sender, MouseEventArgs e)
            {
                if (e.LeftButton != MouseButtonState.Pressed || !pill.IsMouseCaptured || animating) return;
                var position = e.GetPosition(Window);
                if (Math.Abs(position.X - dragStart.X) + Math.Abs(position.Y - dragStart.Y) < 6) return;
                dragMoved = true; pill.ReleaseMouseCapture();
                try { Window.DragMove(); } catch (InvalidOperationException) { }
                SnapAfterDrag();
            };
            Window.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { if (UsesOverview && pageOpen) BackPage(); else if (Find<Grid>("SettingsView").Visibility == Visibility.Visible || detailId != null) Back(); else if (!collapsed) ToggleCollapsed(); e.Handled = true; }
                else if ((e.Key == Key.Enter || e.Key == Key.Space) && collapsed) { OpenFromPill(); e.Handled = true; }
                else if (e.Key == Key.Q && Keyboard.Modifiers == ModifierKeys.Control) { Quit(); e.Handled = true; }
            };
            Window.Closing += delegate
            {
                closing = true;
                if (UsesOverview && graph != null) graph.Close();
                timer.Stop();
                if (taskbarWake != null) taskbarWake.Unregister(null);
                if (taskbarRouteWake != null) taskbarRouteWake.Unregister(null);
                if (taskbarInputTimer != null) taskbarInputTimer.Stop();
                if (tray != null) tray.Dispose();
                trayIcon.Dispose();
            };
            Window.SourceInitialized += delegate
            {
                var source = (HwndSource)PresentationSource.FromVisual(Window);
                source.AddHook(OnDisplayMessage);
                PlaceCorner();
            };
            Window.DpiChanged += delegate { if (options.Taskbar) QueueDisplayPlacement(); };
            Window.Loaded += delegate
            {
                PlaceCorner();
                if (AnimateActivity) { Window.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(350))); }
                Poll();
            };
            trayIcon = MakeIcon();
            Window.Icon = Imaging.CreateBitmapSourceFromHIcon(trayIcon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            if (!options.Taskbar)
            {
                tray = new Forms.NotifyIcon { Icon = trayIcon, Text = Product.Name + " · Agent activity", Visible = true };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show " + Product.Name, null, delegate { Window.Dispatcher.BeginInvoke(new Action(ShowWidget)); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Hide widget", null, delegate { Window.Dispatcher.BeginInvoke(new Action(delegate { Window.Hide(); })); });
            menu.Items.Add("Quit " + Product.Name, null, delegate { Window.Dispatcher.BeginInvoke(new Action(Quit)); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object sender, Forms.MouseEventArgs e) { if (e.Button == Forms.MouseButtons.Left) Window.Dispatcher.BeginInvoke(new Action(ShowWidget)); };
            }
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += delegate
            {
                if (bridge != null && bridge.StopRequested) { Quit(); return; }
                if (!options.Taskbar && wake.WaitOne(0)) ShowWidget();
                tick++;
                if (tick % 3 == 0) Poll();
            };
            timer.Start();
            if (options.Taskbar)
            {
                taskbarWake = ThreadPool.RegisterWaitForSingleObject(wake, delegate
                {
                    Window.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!closing) OpenTaskbarPanel();
                    }), DispatcherPriority.Input);
                }, null, Timeout.Infinite, false);
                if (bridge != null)
                    taskbarRouteWake = ThreadPool.RegisterWaitForSingleObject(bridge.RouteSignal, delegate
                    {
                        Window.Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (closing) return;
                            PillRoute requested;
                            publishedRoutes.TryGetValue(bridge.RequestedRevision, out requested);
                            OpenTaskbarPanel(requested);
                        }), DispatcherPriority.Input);
                    }, null, Timeout.Infinite, false);
            }
            SetModeLabels();
            StyleSelections();
            Poll();
        }
        private void SetModeLabels()
        {
            Find<Button>("SourceButton").Content = preview ? "Go live" : "← Chats";
            Visible("SourceButton", preview || selectedChat != null);
        }
        private void StyleSelections()
        {
            var corners = new[] { "TopLeftButton", "TopRightButton", "BottomLeftButton", "BottomRightButton" };
            for (int i = 0; i < corners.Length; i++) Find<Button>(corners[i]).Background = Palette.Color(i == corner ? "#30FFFFFF" : "#0CFFFFFF");
        }
        private void ReturnToChats()
        {
            if (preview)
            {
                if (graph != null) graph.Close();
                preview = false;
            }
            Back();
            SelectChat(null);
        }

        private void ShowAgentTree()
        {
            Back();
        }
        private void SelectChat(string id)
        {
            if (catalogSnapshot != null && id != null)
            {
                var entry = pillState.Target;
                if (entry == null || entry.Chat.Id != id)
                    entry = catalogSnapshot.ActiveChatEntries.FirstOrDefault(item => item.Chat.Id == id);
                if (pillState.Acknowledge(entry)) UpdateCatalogPill(catalogSnapshot);
            }
            selectedChat = id;
            openAgentAfterPoll = null;
            generation++; detailId = null; agents.Clear(); tree.Clear();
            Find<TreeView>("AgentTreeView").ItemsSource = id == null ? catalogTree.Roots : tree.Roots;
            Visible("GraphButton", false);
            Visible("FilesButton", false);
            Visible("CatalogTools", false);
            Visible("EmptyState", false);
            Text("SummaryTitle", "Loading…");
            Visible("SummaryTitle", true);
            Visible("PanelSpinner", false);
            Text("SourceLabel", "Reading local activity…");
            SetModeLabels();
            Poll();
        }
        private void Poll()
        {
            if (closing) return;
            TickUtility();
            if (preview) { Apply(demo.Poll()); return; }
            if (polling) return;
            polling = true;
            int version = generation;
            var chat = selectedChat;
            var graphChat = graphChatId;
            Task.Factory.StartNew(delegate
            {
                var main = catalog == null ? reader.Poll() : catalog.Poll(chat, graphChat);
                var extra = catalog != null && graphChat != null && graphChat != chat ? catalog.Poll(graphChat) : null;
                var overview = catalog != null && main.Chats == null ? catalog.Poll(null, chat, graphChat) : null;
                return Tuple.Create(main, extra, overview);
            }).ContinueWith(task =>
            {
                if (closing || Window.Dispatcher.HasShutdownStarted) { var observed = task.Exception; return; }
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    polling = false;
                    if (closing || preview) { var observed = task.Exception; return; }
                    if (version != generation)
                    {
                        var observed = task.Exception;
                        Poll();
                        return;
                    }
                    if (task.IsFaulted)
                    {
                        var observed = task.Exception;
                        foreach (var agent in agents) { agent.State = "idle"; agent.Task = "Activity unavailable · retrying"; agent.Ended = agent.Updated; agent.Notify(); }
                        Text("SourceLabel", "Activity unavailable · retrying"); Text("SummaryTitle", "Reconnecting"); Text("PillTitle", "Activity unavailable"); tree.Refresh();
                        Visible("SummaryTitle", true);
                        ShowPillActivity(false);
                        Visible("PanelSpinner", false);
                        if (bridge != null) bridge.Publish("Activity unavailable", "Retrying local activity");
                        if (detailId != null) RefreshDetail();
                        if (graph != null && graphChatId == graphChat) ShowGraphUnavailable(false);
                    }
                    else
                    {
                        Apply(task.Result.Item1);
                        if (openAgentAfterPoll != null && current.Chats == null && current.Connected && !current.CatchingUp)
                        {
                            var agent = openAgentAfterPoll;
                            openAgentAfterPoll = null;
                            if (Find<Grid>("SettingsView").Visibility != Visibility.Visible &&
                                utility.View == UtilityView.Activity && agents.Any(item => item.Id == agent)) OpenDetail(agent);
                        }
                        if (current.Chats != null && selectedChat == null && pendingChatFocus != null)
                            RestoreChatFocus();
                        UpdateUtilityLayout();
                        if (task.Result.Item3 != null)
                        {
                            catalogSnapshot = task.Result.Item3;
                            pillState.Observe(catalogSnapshot);
                            UpdateCatalogPill(catalogSnapshot);
                        }
                        if (graph != null && graphChatId == graphChat)
                        {
                            if (task.Result.Item2 != null) UpdateGraph(task.Result.Item2);
                            else if (chat != null && graphChat == chat && task.Result.Item1.Chats != null)
                                ShowGraphUnavailable(true);
                        }
                    }
                }));
            });
        }
        private void Apply(Snapshot snapshot)
        {
            current = snapshot;
            var treeView = Find<TreeView>("AgentTreeView");
            if (snapshot.Chats != null)
            {
                Visible("GraphButton", false);
                Visible("CatalogTools", true);
                if (selectedChat != null) { selectedChat = null; SetModeLabels(); }
                if (!Object.ReferenceEquals(displayedCatalog, snapshot.Chats))
                {
                    catalogTree.UpdateCatalog(snapshot.Chats);
                    displayedCatalog = snapshot.Chats;
                }
                catalogSnapshot = snapshot;
                pillState.Observe(snapshot);
                RefreshCatalog(snapshot);
                Text("SourceLabel", snapshot.Source);
                UpdateCatalogPill(snapshot);
                return;
            }
            treeView.ItemsSource = tree.Roots;
            Visible("CatalogTools", false);
            Visible("GraphButton", preview || selectedChat != null || snapshot.Agents.Count > 0);
            var expand = Find<Button>("ExpandButton");
            expand.ToolTip = null;
            System.Windows.Automation.AutomationProperties.SetName(expand, "Expand " + Product.Name + " agent activity");
            System.Windows.Automation.AutomationProperties.SetName(treeView, "Session, agents, and activity tree");
            if (!preview && snapshot.Problem != "" && snapshot.Agents.Count == 0 && agents.Count > 0)
            {
                // Do not present stale records as still working after a read failure.
                foreach (var agent in agents) { agent.State = "idle"; agent.Task = "Activity unavailable · reconnecting"; agent.Ended = agent.Updated; agent.Notify(); }
            }
            else
            {
                foreach (var removed in agents.Where(a => !snapshot.Agents.Any(n => n.Id == a.Id)).ToList()) agents.Remove(removed);
                for (int i = 0; i < snapshot.Agents.Count; i++)
                {
                    var next = snapshot.Agents[i];
                    var existing = agents.FirstOrDefault(a => a.Id == next.Id);
                    if (existing == null) agents.Insert(Math.Min(i, agents.Count), next);
                    else { existing.Refresh(next); if (agents.IndexOf(existing) != i) agents.Move(agents.IndexOf(existing), i); }
                }
            }
            var working = agents.Count(a => a.State == "working");
            Visible("PanelSpinner", working > 0);
            var waiting = agents.Count(a => a.State == "waiting");
            var done = agents.Count(a => a.State == "completed");
            var priority = agents.OrderBy(agent => agent.State == "attention" || agent.State == "error" ? 0 :
                agent.State == "working" ? 1 : agent.State == "waiting" ? 2 : agent.State == "completed" ? 3 : 4)
                .ThenByDescending(agent => agent.Updated).FirstOrDefault();
            var status = priority == null ? "No active agents" :
                priority.State == "attention" || priority.State == "error" ? "Needs attention" : priority.StatusLabel;
            var title = priority == null ? status : snapshot.Project;
            var subtitle = priority == null ? "" : ActivityLinks.PlainSummary(priority.ActivityDetail);
            if (subtitle == "") subtitle = priority == null ? "" : status;
            Text("SummaryTitle", status == "Needs attention" ? status : working > 0 ? working + " working" : waiting > 0 ? waiting + " waiting" : done > 0 ? done + " done" : "");
            Visible("SummaryTitle", Find<TextBlock>("SummaryTitle").Text != "");
            ShowPillActivity(priority != null && priority.State == "working");
            Text("PillTitle", title); Text("ProjectLabel", snapshot.Project);
            Text("SourceLabel", snapshot.Source);
            Find<TextBlock>("SourceLabel").ToolTip = snapshot.Problem == "" ? (preview ? "Simulated events for exploring the widget." : "Read-only local activity. No data leaves your computer.") : snapshot.Problem;
            Text("PillSubtitle", preview ? "Preview · simulated activity" : subtitle);
            Visible("EmptyState", agents.Count == 0);
            Text("EmptyHeading", "No agents yet");
            Text("EmptyDescription", snapshot.Problem);
            tree.Update(agents);
            if (detailId != null) RefreshDetail();
            if (graph != null && graphChatId == selectedChat) UpdateGraph(snapshot);
            if (tray != null) tray.Text = Json.Clean(Product.Name + " · " + (preview ? "Preview · " : "") + title, 63);
            if (bridge != null && (preview || catalog == null)) bridge.Publish(title, preview ? snapshot.Source : subtitle,
                priority != null && priority.State == "working", AnimateActivity);
        }
        private void UpdateCatalogPill(Snapshot snapshot)
        {
            var entries = snapshot.ActiveChatEntries;
            var target = pillState.Target;
            bool working = target != null && target.Activity == ChatActivity.Working;
            ShowPillActivity(working);
            if (current.Chats != null)
                Visible("PanelSpinner", entries.Any(entry => entry.Activity == ChatActivity.Working));
            var title = "No active chats";
            var subtitle = "";
            if (target != null)
            {
                if (target.Activity == ChatActivity.Done)
                {
                    title = target.Status;
                    subtitle = String.IsNullOrWhiteSpace(target.Update) ? target.Chat.Title : target.Update;
                }
                else
                {
                    title = target.Chat.Title;
                    if (target.Activity == ChatActivity.Working && !String.IsNullOrWhiteSpace(target.Update))
                        subtitle = target.Update;
                    else if (target.Activity == ChatActivity.Input && !String.IsNullOrWhiteSpace(target.Update) &&
                        target.Update != "Waiting for your input in Codex")
                        subtitle = target.Update;
                    else subtitle = target.Status;
                }
            }
            pillNotice = target == null || !target.NeedsAttention ? utility.Notice() : null;
            if (pillNotice != null)
            {
                title = pillNotice.Title;
                subtitle = pillNotice.Detail;
                target = null;
                working = false;
                ShowPillActivity(false);
            }
            UtilityView destination = pillNotice == null ? UtilityView.Activity : pillNotice.View;
            string idleTitle, idleDetail;
            if (target == null && pillNotice == null && utility.TryIdleStatus(out idleTitle, out idleDetail))
            {
                title = idleTitle;
                subtitle = idleDetail;
                destination = utility.Idle;
            }
            pillDestination = destination;
            pillChat = target == null ? null : target.Chat.Id;
            Text("PillTitle", title);
            Text("PillSubtitle", subtitle);
            var button = Find<Button>("ExpandButton");
            var targetLabel = target == null ? "Open " + UtilityPanel.Name(destination) : "Open " + target.Chat.Title + ", " + target.Status;
            if (target != null && subtitle != target.Chat.Title && subtitle != target.Status)
                targetLabel += ", " + subtitle;
            button.ToolTip = targetLabel;
            System.Windows.Automation.AutomationProperties.SetName(button, targetLabel);
            if (tray != null) tray.Text = Json.Clean(Product.Name + " · " + title, 63);
            if (bridge != null)
            {
                var route = CurrentPillRoute();
                var revision = bridge.Publish(title, subtitle, working, AnimateActivity, route.Identity);
                if (!publishedRoutes.ContainsKey(revision))
                {
                    publishedRoutes.Add(revision, route);
                    routeRevisions.Enqueue(revision);
                    if (routeRevisions.Count > 96) publishedRoutes.Remove(routeRevisions.Dequeue());
                }
            }
            RefreshOverview(snapshot, target, title, subtitle);
        }
        private void RefreshOverview(Snapshot snapshot, ActiveChatEntry target, string title, string detail)
        {
            if (!UsesOverview) return;
            var working = snapshot.WorkingAgents;
            var activityText = working > 0 ? working + (working == 1 ? " agent working" : " agents working") +
                (snapshot.ActiveChats > 0 ? " across " + snapshot.ActiveChats + (snapshot.ActiveChats == 1 ? " chat" : " chats") : "") :
                snapshot.ActiveChats > 0 ? snapshot.ActiveChats + (snapshot.ActiveChats == 1 ? " active chat" : " active chats") : "No active chats";
            var rows = new[] {
                new OverviewRow { View = UtilityView.Activity, Title = "Activity", Detail = activityText, Glyph = Geometry.Parse("M4,3 V13 M4,9 C10,9 11,7 11,5 M4,1 A2,2 0 1 0 4,5 A2,2 0 1 0 4,1 M4,11 A2,2 0 1 0 4,15 A2,2 0 1 0 4,11 M11,1 A2,2 0 1 0 11,5 A2,2 0 1 0 11,1") },
                new OverviewRow { View = UtilityView.System, Title = "System", Detail = utility.OverviewSummary(UtilityView.System), Glyph = Geometry.Parse("M0,8 H3 L6,1 L9,14 L12,6 L14,8 H16") },
                new OverviewRow { View = UtilityView.Usage, Title = "AI Usage", Detail = utility.OverviewSummary(UtilityView.Usage), Glyph = Geometry.Parse("M2,12 A7,7 0 1 1 14,12 M8,10 L11,6") },
                new OverviewRow { View = UtilityView.Recovery, Title = "Recovery", Detail = utility.OverviewSummary(UtilityView.Recovery), Glyph = Geometry.Parse("M8,1 L14,4 V8 C14,12 11,14 8,16 C5,14 2,12 2,8 V4 Z") }
            };
            var items = Find<ItemsControl>("OverviewRows");
            var previous = items.ItemsSource as OverviewRow[];
            if (previous == null) items.ItemsSource = rows;
            else for (var i = 0; i < rows.Length; i++) previous[i].Detail = rows[i].Detail;
            Visible("OverviewFocus", target != null || pillNotice != null);
            Visible("OverviewSpinner", target != null && target.Activity == ChatActivity.Working);
            Visible("OverviewStatusDot", target == null || target.Activity != ChatActivity.Working);
            Text("OverviewFocusState", target == null ? "Needs attention" : target.Status);
            Find<TextBlock>("OverviewFocusState").Foreground = Palette.Color(target == null || target.NeedsAttention ?
                "#E5BE89" : target.Activity == ChatActivity.Working ? "#A4BDE4" : "#BFC5CF");
            Find<System.Windows.Shapes.Ellipse>("OverviewStatusDot").Fill = Find<TextBlock>("OverviewFocusState").Foreground;
            Text("OverviewFocusTitle", title);
            Text("OverviewFocusDetail", detail);
        }
        private void RefreshCatalog(Snapshot snapshot)
        {
            if (snapshot.Chats == null) return;
            Text("ProjectLabel", activeOnly ? "Codex activity" : snapshot.Project);
            Visible("SummaryTitle", false);
            if (activeOnly) activeCatalog.UpdateActiveCatalog(snapshot.ActiveChatEntries.Where(entry => !pillState.IsAcknowledged(entry)));
            var treeView = Find<TreeView>("AgentTreeView");
            treeView.ItemsSource = activeOnly ? activeCatalog.Roots : catalogTree.Roots;
            Find<Button>("AllChatsButton").Background = Palette.Color(activeOnly ? "#0CFFFFFF" : "#30FFFFFF");
            Find<Button>("ActiveChatsButton").Background = Palette.Color(activeOnly ? "#30FFFFFF" : "#0CFFFFFF");
            Find<Button>("ActiveChatsButton").Content = snapshot.ActiveChats > 0 ? "Active (" + snapshot.ActiveChats + ")" : "Active";
            System.Windows.Automation.AutomationProperties.SetName(treeView, activeOnly ? "Active chats" : "Codex projects and chats");
            Text("EmptyHeading", activeOnly && snapshot.Chats.Count > 0 ? "No active chats" : "No local chats yet");
            Text("EmptyDescription", activeOnly && snapshot.Chats.Count > 0 ? "" : snapshot.Problem);
            Visible("EmptyState", activeOnly ? activeCatalog.Roots.Count == 0 : snapshot.Chats.Count == 0);
        }
        private void OpenInCodex(string id)
        {
            if (!options.CodexLauncher(CodexLink.ForChat(id)))
                MessageBox.Show(Window, "Codex Desktop could not open this chat.", Product.Name, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        private void OpenGraph()
        {
            if (current.Chats != null) return;
            if (graph != null && graphChatId != selectedChat) graph.Close();
            if (graph == null)
            {
                graph = new AgentGraphWindow(UsesOverview) { GentleMotion = gentleMotion };
                graph.Owner = Window;
                var trigger = Keyboard.FocusedElement as UIElement;
                graph.Closed += delegate
                {
                    graph = null; graphChatId = null; graphSnapshot = null;
                    if (trigger != null && trigger.IsVisible) trigger.Focus();
                };
            }
            graphChatId = selectedChat;
            var codexChat = graphChatId ?? (!preview && options.Events == "" ? current.FocusedSession : null);
            if (String.IsNullOrEmpty(codexChat) && !preview && options.Events == "") codexChat = current.Session;
            var chatId = CodexLink.ForChat(codexChat) == null ? null : codexChat;
            graph.SetOpenCodex(chatId == null ? (Action)null : delegate { OpenInCodex(chatId); });
            UpdateGraph(current);
            if (!graph.IsVisible) graph.Show();
            if (graph.WindowState == WindowState.Minimized) graph.WindowState = WindowState.Normal;
            graph.Activate();
        }
        private void UpdateGraph(Snapshot snapshot)
        {
            if (snapshot.Chats != null) { ShowGraphUnavailable(true); return; }
            if (!snapshot.Connected && snapshot.Problem != "" && graphSnapshot != null) { ShowGraphUnavailable(false); return; }
            graphSnapshot = snapshot;
            var title = snapshot.Project;
            if (snapshot.Problem != "") title = "Some activity unavailable · " + title;
            else if (snapshot.CatchingUp) title = "Catching up · " + title;
            graph.Update(title, snapshot.Agents, options.Workspace);
        }
        private void ShowGraphUnavailable(bool removed)
        {
            if (graphSnapshot == null) return;
            var title = (removed ? "Chat unavailable · " : "Reconnecting · ") + graphSnapshot.Project;
            graph.Update(title, removed ? Enumerable.Empty<Agent>() : graphSnapshot.Agents, options.Workspace);
        }
        private void OpenDetail(string id)
        {
            activityBackFocus = Keyboard.FocusedElement as UIElement;
            Find<ScrollViewer>("DetailScroll").ScrollToTop();
            detailId = id; Visible("ExpandedView", false); Visible("SettingsView", false); Visible("DetailView", true); RefreshDetail();
            Visible("DetailCodexButton", UsesOverview && CodexLink.ForChat(selectedChat) != null);
            UpdateUtilityLayout();
            if (UsesOverview) Find<Button>("PageBack").Focus();
            else Find<Button>("BackButton").Focus();
            FadeIn(Find<Grid>("DetailView"));
        }

        private static ScrollViewer TreeScroll(DependencyObject item)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            {
                var descendant = VisualTreeHelper.GetChild(item, i);
                var scroll = descendant as ScrollViewer ?? TreeScroll(descendant);
                if (scroll != null) return scroll;
            }
            return null;
        }

        private static Button ChatButton(DependencyObject item, string id)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            {
                var descendant = VisualTreeHelper.GetChild(item, i);
                var button = descendant as Button;
                var chat = button == null ? null : button.Tag as ChatSummary;
                if (chat != null && chat.Id == id && button.CommandParameter == null) return button;
                button = ChatButton(descendant, id);
                if (button != null) return button;
            }
            return null;
        }

        private void RestoreChatFocus()
        {
            var id = pendingChatFocus;
            pendingChatFocus = null;
            var list = Find<TreeView>("AgentTreeView");
            var scroll = TreeScroll(list);
            if (scroll != null) scroll.ScrollToVerticalOffset(catalogOffset);
            Window.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (selectedChat != null || !list.IsVisible || utility.View != UtilityView.Activity) return;
                var row = ChatButton(list, id);
                if (row != null) row.Focus();
            }), DispatcherPriority.Loaded);
        }
        private void RefreshDetail()
        {
            var agent = agents.FirstOrDefault(a => a.Id == detailId);
            if (agent == null) { Back(); return; }
            var summary = agent.ActivitySummary;
            Text("DetailName", agent.DisplayName);
            Text("DetailStatus", agent.StatusLabel);
            var workspace = String.IsNullOrEmpty(agent.Workspace) ? options.Workspace : agent.Workspace;
            var task = Find<ActivityTextBlock>("DetailTask");
            task.Workspace = workspace;
            task.Body = agent.ActivityDetail;
            Find<TextBlock>("DetailStatus").Foreground = agent.AccentBrush;
            var events = agent.Events.Where(entry => !entry.IsLifecycle).OrderByDescending(entry => entry.At).ToList();
            var currentEvent = events.FindIndex(entry => entry.Text == summary || Json.Clean(entry.Text, 180) == summary);
            if (currentEvent >= 0) events.RemoveAt(currentEvent);
            Visible("DetailTask", summary != "");
            Visible("DetailHistory", events.Count > 0);
            var list = Find<ItemsControl>("DetailEvents");
            list.Tag = workspace;
            var shown = list.ItemsSource as IEnumerable<ActivityEvent>;
            if (shown == null || !shown.SequenceEqual(events)) list.ItemsSource = events;
        }
        private void Back()
        {
            bool restore = detailId != null || Find<Grid>("SettingsView").Visibility == Visibility.Visible;
            detailId = null; Visible("ExpandedView", !collapsed); Visible("DetailView", false); Visible("SettingsView", false);
            UpdateUtilityLayout();
            if (restore && activityBackFocus != null && activityBackFocus.IsVisible) activityBackFocus.Focus();
            else if (!UsesOverview) Find<Button>("SettingsButton").Focus();
            if (restore) activityBackFocus = null;
        }
        private void RefreshStartupSetting(string error)
        {
            string command;
            var available = options.Startup.TryRead(out command);
            var toggle = Find<CheckBox>("StartupCheck");
            toggle.IsEnabled = available;
            toggle.IsChecked = available && !String.IsNullOrEmpty(command);
            var hint = error ?? (!available ? "Windows startup settings are unavailable."
                : toggle.IsChecked == true && command != options.Startup.Command
                    ? "Another copy is registered. Turn this off and back on to use this copy."
                    : "");
            Text("StartupStatus", hint);
            Visible("StartupStatus", hint != "");
        }

        private void ShowSettings()
        {
            settingsAgent = detailId;
            activityBackFocus = Keyboard.FocusedElement as UIElement;
            if (UsesOverview) BeginPage();
            detailId = null; Visible("ExpandedView", false); Visible("DetailView", false); Visible("SettingsView", true);
            UpdateUtilityLayout();
            SetIdleMetric(utility.Idle);
            if (UsesOverview) Text("PageTitle", "Settings");
            if (options.Taskbar)
            {
                Find<Slider>("PanelHorizontalOffset").Value = panelHorizontalOffset;
                Find<Slider>("PanelTaskbarGap").Value = panelTaskbarGap;
            }
            RefreshStartupSetting(null);
            if (UsesOverview) Find<Button>("PageBack").Focus();
            else Find<Button>("SettingsBackButton").Focus();
            FadeIn(Find<Grid>("SettingsView"));
        }

        private void SetIdleMetric(UtilityView view)
        {
            utility.SetIdle(view);
            var names = new[] { "IdleActivity", "IdleSystem", "IdleUsage" };
            for (var i = 0; i < names.Length; i++)
            {
                var button = Find<Button>(names[i]);
                var selected = (UtilityView)i == view;
                button.Background = selected ? Palette.Color("#2AFFFFFF") : Brushes.Transparent;
                System.Windows.Automation.AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
            }
            TickUtility();
        }

        private void LeaveSettings()
        {
            var previous = settingsAgent;
            settingsAgent = null;
            Back();
            if (previous != null && agents.Any(item => item.Id == previous)) OpenDetail(previous);
        }
        private bool AnimateActivity { get { return gentleMotion && SystemParameters.ClientAreaAnimation; } }

        private void ShowPillActivity(bool working)
        {
            Visible("PillSpinner", working);
            Visible("PillOpenGlyph", !working);
        }

        private void RefreshSpinner(FrameworkElement spinner)
        {
            var rotation = (RotateTransform)spinner.RenderTransform;
            if (!spinner.IsVisible || !AnimateActivity)
            {
                rotation.BeginAnimation(RotateTransform.AngleProperty, null);
                return;
            }
            if (!rotation.HasAnimatedProperties)
                rotation.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1050)) { RepeatBehavior = RepeatBehavior.Forever });
        }

        private void FadeIn(UIElement target)
        {
            if (AnimateActivity) target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        }
        private void HeaderDrag(object sender, MouseButtonEventArgs e)
        {
            var source = e.OriginalSource as DependencyObject;
            while (source != null && source != sender) { if (source is Button) return; source = VisualTreeHelper.GetParent(source); }
            if (animating) return;
            try { Window.DragMove(); } catch (InvalidOperationException) { }
            SnapAfterDrag();
        }
        private Rect WorkArea()
        {
            var handle = new WindowInteropHelper(Window).Handle;
            if (handle == IntPtr.Zero) return SystemParameters.WorkArea;
            var screen = MonitorLayout.ForWindow(handle).WorkArea;
            var source = PresentationSource.FromVisual(Window);
            var matrix = source != null && source.CompositionTarget != null ? source.CompositionTarget.TransformFromDevice : Matrix.Identity;
            return new Rect(matrix.Transform(new Point(screen.Left, screen.Top)), matrix.Transform(new Point(screen.Right, screen.Bottom)));
        }
        private void PlaceCorner()
        {
            if (animating) return;
            var handle = new WindowInteropHelper(Window).Handle;
            if (handle == IntPtr.Zero) return;
            var monitor = options.Taskbar ? MonitorLayout.Primary() : MonitorLayout.ForWindow(handle);
            var size = monitor.LogicalWorkSize;
            if (options.Taskbar)
            {
                var area = new Rect(size);
                double horizontalRoom = Math.Max(0, area.Width - Window.Width);
                double verticalRoom = Math.Max(0, area.Height - Window.Height);
                double gap = Math.Min(panelTaskbarGap, verticalRoom);
                var left = Math.Min(panelHorizontalOffset, horizontalRoom);
                var top = TaskbarAtTop(monitor.Bounds) ? gap : verticalRoom - gap;
                var placed = new Rect(left, top, Window.Width, Window.Height);
                var visible = Rect.Intersect(placed, area);
                // Tuck the panel's edge without drawing or accepting input over the taskbar.
                visible.Offset(-left, -top);
                Window.Clip = visible.Width == Window.Width && visible.Height == Window.Height
                    ? null : new RectangleGeometry(visible);
                MonitorLayout.MoveWindow(handle, monitor.WorkPosition(left, top));
                ApplyPanelRegion(monitor);
                return;
            }
            var x = corner % 2 == 0 ? 8 : size.Width - Window.Width - 8;
            var y = corner < 2 ? 8 : size.Height - Window.Height - 8;
            MonitorLayout.MoveWindow(handle, monitor.WorkPosition(Math.Max(0, x), Math.Max(0, y)));
            StyleSelections();
        }

        private IntPtr OnDisplayMessage(IntPtr hwnd, int message, IntPtr setting, IntPtr data, ref bool handled)
        {
            // Display topology and the usable area can change independently of DPI.
            if (message == 0x007E || message == 0x001A && setting.ToInt64() == 0x002F)
                QueueDisplayPlacement();
            return IntPtr.Zero;
        }

        private void QueueDisplayPlacement()
        {
            if (displayPlacementPending || closing) return;
            displayPlacementPending = true;
            Window.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (animating) return; // The resize completion applies the pending placement.
                ApplyDisplayPlacement();
            }), DispatcherPriority.Background);
        }

        private void ApplyDisplayPlacement()
        {
            displayPlacementPending = false;
            if (!closing && Window.IsVisible) PlaceCorner();
        }

        private static bool TaskbarAtTop(Rect screen)
        {
            var taskbar = FindWindow("Shell_TrayWnd", null);
            NativeRect bounds;
            return taskbar != IntPtr.Zero && GetWindowRect(taskbar, out bounds) &&
                bounds.Top < screen.Top + screen.Height / 2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string windowName);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr region);

        private void ApplyPanelRegion(MonitorLayout monitor)
        {
            var source = PresentationSource.FromVisual(Window) as HwndSource;
            if (source == null || source.CompositionTarget == null) return;
            if (Window.Clip == null)
            {
                SetWindowRgn(source.Handle, IntPtr.Zero, true);
                return;
            }
            var clip = Window.Clip.Bounds;
            var region = CreateRectRgn((int)Math.Ceiling(clip.Left * monitor.ScaleX), (int)Math.Ceiling(clip.Top * monitor.ScaleY),
                (int)Math.Floor(clip.Right * monitor.ScaleX), (int)Math.Floor(clip.Bottom * monitor.ScaleY));
            // Windows owns the region after a successful call.
            if (region != IntPtr.Zero && SetWindowRgn(source.Handle, region, true) == 0) DeleteObject(region);
        }

        private static bool MouseButtonDown(int key) { return GetAsyncKeyState(key) < 0; }
        private static bool AnyMouseButtonDown()
        {
            return MouseButtonDown(1) || MouseButtonDown(2) || MouseButtonDown(4) ||
                MouseButtonDown(5) || MouseButtonDown(6);
        }
        private static bool IsTaskbarPoint(Drawing.Point point)
        {
            var taskbar = FindWindow("Shell_TrayWnd", null);
            NativeRect bounds;
            return taskbar != IntPtr.Zero && GetWindowRect(taskbar, out bounds) &&
                point.X >= bounds.Left && point.X < bounds.Right && point.Y >= bounds.Top && point.Y < bounds.Bottom;
        }
        private void CheckTaskbarOutsideClick()
        {
            bool down = AnyMouseButtonDown();
            bool pressed = down && !pointerWasDown;
            pointerWasDown = down;
            if (utility.DialogOpen || !Window.IsVisible) return;
            if (pressed)
            {
                var pointer = Forms.Cursor.Position;
                var bounds = Window.Clip == null ? new Rect(0, 0, Window.ActualWidth, Window.ActualHeight) : Window.Clip.Bounds;
                if (!bounds.Contains(Window.PointFromScreen(new Point(pointer.X, pointer.Y))) &&
                    !ContainsPointer(graph, pointer))
                {
                    if (!MouseButtonDown(1) || !IsTaskbarPoint(pointer))
                    {
                        HideTaskbarPanel();
                        return;
                    }
                    // Let the native dot. button toggle the still-open panel on mouse-up.
                    pendingTaskbarDismiss = true;
                    taskbarDismissAfter = null;
                }
            }
            if (!pendingTaskbarDismiss || down) return;
            var now = DateTime.UtcNow;
            if (!taskbarDismissAfter.HasValue) taskbarDismissAfter = now.AddMilliseconds(160);
            else if (now >= taskbarDismissAfter.Value) HideTaskbarPanel();
        }

        private static bool ContainsPointer(Window surface, System.Drawing.Point pointer)
        {
            return surface != null && surface.IsVisible &&
                new Rect(0, 0, surface.ActualWidth, surface.ActualHeight).Contains(surface.PointFromScreen(new Point(pointer.X, pointer.Y)));
        }

        private void SnapAfterDrag()
        {
            var area = WorkArea();
            corner = (Window.Left + Window.Width / 2 < area.Left + area.Width / 2 ? 0 : 1) + (Window.Top + Window.Height / 2 < area.Top + area.Height / 2 ? 0 : 2);
            if (Math.Min(Math.Abs(Window.Left - area.Left), Math.Abs(Window.Left + Window.Width - area.Right)) < 60 || Math.Min(Math.Abs(Window.Top - area.Top), Math.Abs(Window.Top + Window.Height - area.Bottom)) < 60) PlaceCorner();
            Window.Left = Math.Max(area.Left, Math.Min(area.Right - Window.Width, Window.Left));
            Window.Top = Math.Max(area.Top, Math.Min(area.Bottom - Window.Height, Window.Top));
            SavePreferences();
        }
        private void ToggleCollapsed()
        {
            if (options.Taskbar) { HideTaskbarPanel(); return; }
            if (animating) return;
            collapsed = !collapsed;
            if (collapsed && pageOpen) ClosePage();
            if (collapsed && !preview && catalog != null && selectedChat != null)
            {
                if (catalogSnapshot != null) UpdateCatalogPill(catalogSnapshot);
                SelectChat(null);
            }
            UpdateUtilityLayout();
            double width = collapsed ? 260 : ExpandedWidth;
            double height = collapsed ? 76 : ExpandedHeight;
            var area = WorkArea();
            var left = Math.Max(area.Left, Math.Min(area.Right - width, corner % 2 == 1 ? Window.Left + Window.Width - width : Window.Left));
            var top = Math.Max(area.Top, Math.Min(area.Bottom - height, corner >= 2 ? Window.Top + Window.Height - height : Window.Top));
            if (collapsed) { Visible("ExpandedView", false); Visible("SettingsView", false); Visible("DetailView", false); }
            else if (!pageOpen) Visible("ExpandedView", true);
            Visible("PillView", collapsed);
            if (!collapsed && pendingExpansionRoute != null)
            {
                var route = pendingExpansionRoute;
                pendingExpansionRoute = null;
                OpenPill(route);
            }
            Find<Border>("Surface").CornerRadius = new CornerRadius(collapsed ? 13 : 15);
            if (!AnimateActivity) { Window.Width = width; Window.Height = height; Window.Left = left; Window.Top = top; return; }
            animating = true;
            AnimateWindow(FrameworkElement.WidthProperty, width);
            AnimateWindow(Window.LeftProperty, left);
            AnimateWindow(Window.TopProperty, top);
            var animation = new DoubleAnimation(height, TimeSpan.FromMilliseconds(270)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            animation.Completed += delegate
            {
                Window.BeginAnimation(FrameworkElement.HeightProperty, null); Window.Height = height;
                Window.BeginAnimation(FrameworkElement.WidthProperty, null); Window.Width = width;
                Window.BeginAnimation(Window.LeftProperty, null); Window.Left = left;
                Window.BeginAnimation(Window.TopProperty, null); Window.Top = top;
                animating = false;
                if (displayPlacementPending) ApplyDisplayPlacement();
                if (!collapsed) FadeIn(Find<Grid>(UsesOverview ? "OverviewView" : "ExpandedView"));
                if (expandRequested) { expandRequested = false; RequestExpand(); }
            };
            Window.BeginAnimation(FrameworkElement.HeightProperty, animation);
        }
        private void AnimateWindow(DependencyProperty property, double value)
        {
            Window.BeginAnimation(property, new DoubleAnimation(value, TimeSpan.FromMilliseconds(270)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        private void RequestExpand()
        {
            if (animating) { expandRequested = true; return; }
            if (collapsed) ToggleCollapsed();
        }
        private void OpenFromPill()
        {
            if (collapsed) pendingExpansionRoute = CurrentPillRoute();
            RequestExpand();
        }
        private void OpenTaskbarPanel(PillRoute requested = null)
        {
            var route = requested ?? CurrentPillRoute();
            if (Window.IsVisible)
            {
                if (UsesOverview && openedTarget != route.Identity)
                { OpenPill(route); return; }
                HideTaskbarPanel();
                return;
            }
            Window.Show();
            PlaceCorner();
            Window.Activate();
            Back();
            OpenPill(route);
            TickUtility();
            pointerWasDown = AnyMouseButtonDown();
            taskbarInputTimer.Start();
            FadeIn(Find<Grid>(UsesOverview ? "OverviewView" : "ExpandedView"));
        }

        private PillRoute CurrentPillRoute()
        {
            return new PillRoute { Notice = pillNotice, Chat = pillChat, Entry = pillState.Target,
                Destination = pillDestination, Identity = PillIdentity() };
        }

        private void OpenPill(PillRoute route)
        {
            var entry = route.Entry;
            bool opensChat = route.Chat != null && entry != null &&
                (entry.Activity == ChatActivity.Working || entry.Activity == ChatActivity.Done || entry.NeedsAttention);
            if (!UsesOverview || opensChat)
            {
                RoutePill(route);
                return;
            }

            openedTarget = route.Identity;
            if (pageOpen) ClosePage();
        }

        private void RoutePill(PillRoute route = null)
        {
            if (preview || catalogSnapshot == null) return;
            route = route ?? CurrentPillRoute();
            var notice = route.Notice;
            var chat = route.Chat;
            var entry = route.Entry;
            openedTarget = route.Identity;
            if (UsesOverview && notice == null && chat == null && route.Destination == UtilityView.Activity) return;
            SelectUtility(route.Destination);
            if (notice != null)
            {
                utility.OpenNotice(notice);
                UpdateCatalogPill(catalogSnapshot);
            }
            else if (chat != null)
            {
                if (selectedChat != chat) SelectChat(chat);
                if (UsesOverview && entry != null && entry.Chat.Id == chat && entry.ResultAgent != null)
                {
                    if (agents.Any(item => item.Id == entry.ResultAgent)) OpenDetail(entry.ResultAgent);
                    else openAgentAfterPoll = entry.ResultAgent;
                }
            }
        }

        private string PillIdentity()
        {
            if (pillNotice != null) return pillNotice.Key;
            var target = pillState.Target;
            return pillChat != null && target != null
                ? pillChat + ":" + target.Activity + ":" + target.StartedAt.Ticks
                : pillDestination.ToString();
        }

        private void SelectUtility(UtilityView view)
        {
            bool changedPage = utility.View != view || !pageOpen;
            if (UsesOverview) BeginPage();
            Back();
            if (view == utility.View) utility.ResetDetails();
            utility.Select(view);
            if (changedPage) Find<ScrollViewer>("UtilityScroll").ScrollToTop();
            if (view == UtilityView.Activity)
            {
                if (current.Chats != null) RefreshCatalog(current);
                else if (current.Connected) Apply(current);
            }
            UpdateUtilityLayout();
            TickUtility();
        }

        private void UpdateUtilityLayout()
        {
            bool activity = utility.View == UtilityView.Activity;
            Visible("OverviewView", UsesOverview && !collapsed && !pageOpen);
            Visible("DetailHost", !UsesOverview || pageOpen && !collapsed);
            Visible("PageChrome", UsesOverview && pageOpen);
            Visible("DragHeader", !UsesOverview);
            Visible("BackButton", !UsesOverview);
            Visible("SettingsBackButton", !UsesOverview);
            Find<Grid>("ExpandedView").RowDefinitions[0].Height = new GridLength(UsesOverview ? 0 : 54);
            Visible("ContentArea", activity);
            Visible("Footer", activity);
            Visible("FilesButton", UsesOverview && Find<Button>("GraphButton").Visibility == Visibility.Visible);
            Visible("ChatCodexButton", UsesOverview && CodexLink.ForChat(selectedChat) != null);
            if (UsesOverview) Visible("SourceButton", false);
            Visible("UtilityScroll", !activity);
            Visible("UtilityFooter", !activity);
            if (!activity)
            {
                Text("ProjectLabel", UtilityPanel.Name(utility.View));
                Visible("SummaryTitle", false);
                Visible("PanelSpinner", false);
            }
            if (pageOpen)
                Text("PageTitle", Find<Grid>("SettingsView").Visibility == Visibility.Visible ? "Settings" :
                    activity ? (selectedChat == null ? "Activity" : Find<TextBlock>("ProjectLabel").Text) : UtilityPanel.Name(utility.View));
            var showTabs = UsesOverview && pageOpen && activity && Find<Grid>("SettingsView").Visibility != Visibility.Visible;
            Visible("ActivityNavigation", showTabs);
            SetPageTab("ActivityChatsTab", selectedChat == null, true);
            SetPageTab("ActivityAgentsTab", selectedChat != null, selectedChat != null);
            SetPageTab("ActivityGraphTab", false, selectedChat != null && Find<Button>("GraphButton").Visibility == Visibility.Visible);
        }

        private void SetPageTab(string name, bool selected, bool enabled)
        {
            var tab = Find<Button>(name);
            tab.IsEnabled = enabled;
            tab.Tag = selected ? "True" : "False";
            System.Windows.Automation.AutomationProperties.SetItemStatus(tab, selected ? "Selected" : "");
        }

        private void TickUtility()
        {
            var expanded = Window.IsVisible && Find<Grid>("ExpandedView").IsVisible;
            if (!preview && catalog != null) utility.Tick(expanded, collapsed || !Window.IsVisible, UsesOverview && Window.IsVisible && !collapsed);
        }

        private void BeginPage()
        {
            if (pageOpen) return;
            overviewReturnFocus = Keyboard.FocusedElement as UIElement;
            pageOpen = true;
            UpdateUtilityLayout();
            FadeIn(Find<Grid>("DetailHost"));
            Window.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (pageOpen && !Find<Grid>("DetailHost").IsKeyboardFocusWithin) Find<Button>("PageBack").Focus();
            }), DispatcherPriority.Input);
        }

        private void BackPage()
        {
            if (Find<Grid>("SettingsView").Visibility == Visibility.Visible) ClosePage();
            else if (detailId != null) Back();
            else if (utility.GoBack()) return;
            else if (selectedChat != null && utility.View == UtilityView.Activity) SelectChat(null);
            else ClosePage();
        }

        private void ClosePage()
        {
            pageOpen = false;
            openAgentAfterPoll = null;
            utility.ResetDetails();
            Back();
            if (Window.IsVisible && !collapsed && overviewReturnFocus != null && overviewReturnFocus.IsVisible) overviewReturnFocus.Focus();
            overviewReturnFocus = null;
        }

        private void HideTaskbarPanel()
        {
            if (!Window.IsVisible) return;
            taskbarInputTimer.Stop();
            if (pageOpen) ClosePage();
            if (graph != null) graph.Close();
            pendingTaskbarDismiss = false;
            taskbarDismissAfter = null;
            Window.Hide();
            if (selectedChat != null) SelectChat(null);
        }

        private void ShowWidget() { Window.Show(); RequestExpand(); Window.Activate(); if (!pageOpen) Back(); }
        private void Quit() { closing = true; Window.Close(); Application.Current.Shutdown(); }
        private string TaskbarPositionPath
        {
            get { return Path.Combine(options.Workspace, Product.DataDirectory, "taskbar-panel.json"); }
        }
        private void LoadTaskbarPosition()
        {
            var horizontal = Find<Slider>("PanelHorizontalOffset");
            var gap = Find<Slider>("PanelTaskbarGap");
            try
            {
                if (File.Exists(TaskbarPositionPath))
                {
                    var position = Json.Parse(File.ReadAllText(TaskbarPositionPath));
                    var savedHorizontal = Json.Get(position, "horizontalOffset");
                    var savedGap = Json.Get(position, "taskbarGap");
                    if (savedHorizontal is int) horizontal.Value = (int)savedHorizontal;
                    if (savedGap is int) gap.Value = (int)savedGap;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            panelHorizontalOffset = (int)horizontal.Value;
            panelTaskbarGap = (int)gap.Value;
        }
        private void ApplyTaskbarPosition()
        {
            panelHorizontalOffset = (int)Find<Slider>("PanelHorizontalOffset").Value;
            panelTaskbarGap = (int)Find<Slider>("PanelTaskbarGap").Value;
            PlaceCorner();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TaskbarPositionPath));
                File.WriteAllText(TaskbarPositionPath, new JavaScriptSerializer().Serialize(new {
                    horizontalOffset = panelHorizontalOffset, taskbarGap = panelTaskbarGap
                }));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        private void LoadPreferences()
        {
            gentleMotion = SystemParameters.ClientAreaAnimation;
            try
            {
                var path = Path.Combine(options.Workspace, Product.DataDirectory, "preferences.json");
                if (!File.Exists(path)) return;
                var prefs = Json.Parse(File.ReadAllText(path));
                object value;
                if ((value = Json.Get(prefs, "corner")) is int) corner = Math.Max(0, Math.Min(3, (int)value));
                if ((value = Json.Get(prefs, "topmost")) is bool) Window.Topmost = (bool)value;
                if ((value = Json.Get(prefs, "motion")) is bool) gentleMotion = (bool)value && SystemParameters.ClientAreaAnimation;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        private void SavePreferences()
        {
            StyleSelections();
            try
            {
                var folder = Path.Combine(options.Workspace, Product.DataDirectory); Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "preferences.json"), new JavaScriptSerializer().Serialize(new { corner = corner, topmost = Window.Topmost, motion = gentleMotion }));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        private static Drawing.Icon MakeIcon()
        {
            using (var bitmap = new Drawing.Bitmap(32, 32))
            using (var graphics = Drawing.Graphics.FromImage(bitmap))
            using (var pen = new Drawing.Pen(Drawing.Color.FromArgb(225, 225, 225), 2.2f))
            {
                graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                graphics.Clear(Drawing.Color.Transparent);
                graphics.TranslateTransform(16, 16); graphics.RotateTransform(45); graphics.DrawEllipse(pen, -12, -6, 24, 12); graphics.RotateTransform(-90); graphics.DrawEllipse(pen, -12, -6, 24, 12);
                graphics.ResetTransform(); graphics.FillEllipse(Drawing.Brushes.White, 14, 14, 4, 4);
                var handle = bitmap.GetHicon();
                try { return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone(); }
                finally { DestroyIcon(handle); }
            }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    }
}
