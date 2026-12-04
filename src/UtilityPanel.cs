using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace DotWidget
{
    internal enum UtilityView { Activity, System, Usage, Recovery }
    internal sealed class UtilityNotice
    {
        internal string Key, Title, Detail, Target;
        internal DateTime? Expiry;
        internal ProcessSample Process;
        internal UtilityView View;
    }

    internal sealed class UtilityPanel
    {
        private readonly Window window;
        private readonly StackPanel body;
        private readonly Func<bool, SystemSnapshot> readSystem;
        private readonly Action changed;
        private readonly string settingsPath;
        private readonly Func<string, UsageSnapshot> readUsage;
        private readonly Func<string, RecoverySnapshot> readRecovery;
        private TextBlock current, status;
        private ListView processes;
        private string processSort = "Cpu";
        private StackPanel controls;
        private StackPanel resultActions;
        private StackPanel facts, navigation, processControls;
        private Button processInspect, processWait, processWatch;
        private readonly TextBlock footerCaption;
        private readonly Button footerAction;
        private Panel actionHost;
        private string renderedFacts;
        private ProcessSample[] renderedProcesses;
        private ProcessRow processSelection;
        private readonly HashSet<string> expandedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Stack<Action> back = new Stack<Action>();
        private bool recoveryUnavailable;
        private SystemSnapshot system;
        private UsageSnapshot usage;
        private RecoverySnapshot recovery;
        private DateTime systemAt, usageAt, recoveryAt;
        private string executable, usageProblem, backupReceipt;
        private readonly List<WatchedService> services = new List<WatchedService>();
        private readonly HashSet<string> watchedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> acknowledged = new HashSet<string>(StringComparer.Ordinal);
        private CrashRecord crash;
        private DateTime watchAt;
        private bool watchBusy, spikeAlerts;
        private int cpuHigh, memoryHigh;
        private DateTime cpuSince, memorySince;
        private StartupEntry[] startupBaseline;
        private bool systemBusy, usageBusy, recoveryBusy, closed;
        private bool systemUnavailable;
        private bool watchUsage, watchRecovery;
        private readonly Dictionary<WatchedService, TextBlock> serviceLabels = new Dictionary<WatchedService, TextBlock>();
        internal bool DialogOpen { get; private set; }
        internal UtilityView View { get; private set; }
        internal UtilityView Idle { get; private set; }

        internal UtilityPanel(Window window, string settingsPath, Func<string, UsageSnapshot> readUsage,
            Func<string, RecoverySnapshot> readRecovery, Func<bool, SystemSnapshot> readSystem, Action changed)
        {
            this.window = window;
            body = (StackPanel)window.FindName("UtilityBody");
            footerCaption = (TextBlock)window.FindName("UtilityFooterCaption");
            footerAction = (Button)window.FindName("UtilityFooterAction");
            footerAction.Click += delegate
            {
                if (View == UtilityView.System) Launch("taskmgr.exe");
                else if (View == UtilityView.Recovery) ChooseBackupReceipt();
                else if (usage == null && usageProblem != null && usageProblem.Contains("executable")) ChooseCodex();
                else if (usage == null) Launch("codex://");
                else Launch("https://chatgpt.com/settings/usage");
            };
            this.changed = changed;
            this.settingsPath = settingsPath;
            this.readUsage = readUsage;
            this.readRecovery = readRecovery;
            this.readSystem = readSystem ?? new SystemSampler().Read;
            try
            {
                var settings = Json.Parse(File.ReadAllText(settingsPath));
                executable = Json.Text(settings, "codexExecutable");
                backupReceipt = Json.Text(settings, "backupReceipt");
                spikeAlerts = Object.Equals(Json.Get(settings, "spikeAlerts"), true);
                watchUsage = Object.Equals(Json.Get(settings, "watchUsage"), true);
                watchRecovery = Object.Equals(Json.Get(settings, "watchRecovery"), true);
                foreach (var row in Rows(settings, "services"))
                {
                    var endpoint = Json.Text(row, "Endpoint");
                    if (LocalMonitoring.ValidEndpoint(endpoint))
                        services.Add(new WatchedService { Endpoint = endpoint, Name = Json.Text(row, "Name"), Log = Json.Text(row, "Log") });
                }
                foreach (var item in (Json.Get(settings, "watchedProcesses") as object[] ?? new object[0]).OfType<string>())
                    watchedProcesses.Add(item);
                if (Json.Get(settings, "startupBaseline") is object[])
                    startupBaseline = Rows(settings, "startupBaseline").Select(row =>
                        new StartupEntry { Source = Json.Text(row, "Source"), Name = Json.Text(row, "Name") }).ToArray();
                UtilityView idle;
                if (Enum.TryParse(Json.Text(settings, "idle"), out idle) && (idle == UtilityView.System || idle == UtilityView.Usage)) Idle = idle;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            window.Closed += delegate { closed = true; };
        }

        internal static string Name(UtilityView view)
        {
            return view == UtilityView.Usage ? "AI Usage" : view.ToString();
        }

        internal void Select(UtilityView view)
        {
            if (View == view) return;
            View = view;
            body.Children.Clear();
            current = status = null;
            processes = null;
            controls = null;
            resultActions = null;
            facts = navigation = processControls = null;
            actionHost = null;
            back.Clear();
            renderedFacts = null;
            renderedProcesses = null;
            processSelection = null;
            processInspect = processWait = processWatch = null;
            serviceLabels.Clear();
            if (view != UtilityView.Activity)
            {
                current = Text("", 11, "#ACB4C0");
                facts = new StackPanel();
                body.Children.Add(facts);
                body.Children.Add(current);
                if (view == UtilityView.System)
                {
                    navigation = new StackPanel { Orientation = Orientation.Horizontal, Height = 35 };
                    body.Children.Add(new Border { BorderBrush = Palette.Color("#35383E"), BorderThickness = new Thickness(0,0,0,1),
                        Margin = new Thickness(3, 0, 3, 4), Child = navigation });
                }
                controls = new StackPanel();
                body.Children.Add(controls);
                status = Text("", 11, "#ACB4C0");
                var statusStyle = new Style(typeof(TextBlock));
                statusStyle.Triggers.Add(new Trigger { Property = TextBlock.TextProperty, Value = "",
                    Setters = { new Setter(UIElement.VisibilityProperty, Visibility.Collapsed) } });
                status.Style = statusStyle;
                body.Children.Add(status);
                resultActions = new StackPanel();
                body.Children.Add(resultActions);
                var commands = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
                controls.Children.Add(commands);
                actionHost = commands;
            }
            if (view == UtilityView.System)
            {
                systemAt = DateTime.MinValue;
                foreach (var section in new[] { "Processes", "Ports", "Services", "Tools" })
                {
                    var selected = section;
                    var tab = new Button { Content = selected, Style = (Style)window.FindResource("DotTab"), Margin = new Thickness(0,0,15,0) };
                    tab.Click += delegate { SelectSystemSection(selected); };
                    navigation.Children.Add(tab);
                }
                processControls = new StackPanel();
                controls.Children.Add(processControls);
                processes = Table("Processes by executable", 142);
                processes.SelectedValuePath = "Key";
                var table = (GridView)processes.View;
                AddProcessColumn(table, "Process", "Name", 168, "DotProcessName");
                AddProcessColumn(table, "CPU", "Cpu", 52, null);
                AddProcessColumn(table, "Memory", "Memory", 89, null);
                processes.SelectionChanged += delegate
                {
                    var row = processes.SelectedItem as ProcessRow;
                    if (row != null)
                    {
                        processSelection = row;
                        processInspect.Content = row.Sample != null ? "Inspect process" : row.Expanded ? "Select a process" : "Expand group";
                        processWait.IsEnabled = processWatch.IsEnabled = row.Sample != null && !row.Exited;
                    }
                };
                processControls.Children.Add(processes);
                var actions = new WrapPanel();
                processControls.Children.Add(actions);
                processInspect = AddButton(actions, "Inspect process", InspectProcess);
                processWait = AddButton(actions, "Check hang", InspectWait);
                processWatch = AddButton(actions, "Watch crashes", WatchProcess);
                processes.PreviewKeyDown += delegate(object sender, KeyEventArgs args)
                {
                    var row = processes.SelectedItem as ProcessRow;
                    if (row == null || row.Sample != null || (args.Key != Key.Enter && args.Key != Key.Right && args.Key != Key.Left)) return;
                    if (args.Key == Key.Enter || args.Key == Key.Right && !expandedProcesses.Contains(row.Group) ||
                        args.Key == Key.Left && expandedProcesses.Contains(row.Group)) ToggleProcesses(row);
                    args.Handled = true;
                };
                processes.PreviewMouseLeftButtonUp += delegate(object sender, MouseButtonEventArgs args)
                {
                    var item = ItemsControl.ContainerFromElement(processes, args.OriginalSource as DependencyObject) as ListViewItem;
                    var row = item == null ? null : item.Content as ProcessRow;
                    if (row == null || row.Sample != null || args.GetPosition(item).X > 26) return;
                    processes.SelectedItem = row;
                    ToggleProcesses(row);
                    args.Handled = true;
                };
                processes.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs args)
                {
                    var item = ItemsControl.ContainerFromElement(processes, args.OriginalSource as DependencyObject) as ListViewItem;
                    if (item != null && args.GetPosition(item).X > 26) InspectProcess();
                };
                SelectSystemSection("Processes");
            }
            else if (view == UtilityView.Usage)
            {
                Button("Refresh", () => RefreshUsage(true));
                Button(watchUsage ? "Stop expiry alerts" : "Watch reset expiries", delegate
                {
                    watchUsage = !watchUsage; Save(); Rebuild(); changed();
                });
                Button("Change Codex executable", ChooseCodex);
            }
            else if (view == UtilityView.Recovery)
            {
                Button("Refresh", () => RefreshRecovery(true));
                Button(watchRecovery ? "Stop restart alerts" : "Watch for restarts", delegate
                {
                    watchRecovery = !watchRecovery; Save(); Rebuild(); changed();
                });
            }
            Render();
        }

        internal void SetIdle(UtilityView view)
        {
            if (Idle == view) return;
            Idle = view;
            Save();
            changed();
        }

        private void SelectSystemSection(string section)
        {
            ResetDetails();
            serviceLabels.Clear();
            resultActions.Children.Clear();
            status.Text = "";
            processControls.Visibility = section == "Processes" ? Visibility.Visible : Visibility.Collapsed;
            foreach (Button tab in navigation.Children.OfType<Button>().Take(4))
            {
                var selected = (string)tab.Content == section;
                tab.Tag = selected ? "True" : "False";
                System.Windows.Automation.AutomationProperties.SetItemStatus(tab, selected ? "Selected" : "");
            }
            if (section == "Ports") ShowPorts();
            if (section == "Services") ConfigureServices();
            if (section == "Tools") ShowDiagnostics();
        }

        private void ShowDiagnostics()
        {
            AddTool("Folder sizes", "Find the largest folders under a chosen path", ScanFolder);
            AddTool("File locks", "See which processes are using a file", FileUsers);
            AddTool("Command resolution", "Check which executable PowerShell finds first", ShowToolchain);
            AddTool("Startup changes", "Compare with the last review", ReviewStartup);
            AddTool(spikeAlerts ? "Stop resource alerts" : "Watch resource spikes", "Sustained CPU or memory usage", delegate
            {
                spikeAlerts = !spikeAlerts;
                cpuHigh = memoryHigh = 0;
                Save();
                SelectSystemSection("Tools");
                changed();
            });
        }

        private void AddTool(string name, string description, Action action)
        {
            var button = new Button { Style = (Style)window.FindResource("DotCard"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(3, 4, 3, 4), BorderBrush = Palette.Color("#35383E"),
                BorderThickness = new Thickness(0, 0, 0, 1) };
            var row = new DockPanel();
            var arrow = Text("›", 14, "#AAB1BE");
            arrow.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(arrow, Dock.Right);
            row.Children.Add(arrow);
            var labels = new StackPanel();
            var title = Text(name, 12, "#EEF0F4");
            title.FontWeight = FontWeights.SemiBold;
            labels.Children.Add(title);
            labels.Children.Add(Text(description, 11, "#AAB1BE"));
            row.Children.Add(labels);
            button.Content = row;
            button.Click += delegate { action(); };
            resultActions.Children.Add(button);
        }

        private static IEnumerable<Dictionary<string, object>> Rows(Dictionary<string, object> value, string key)
        {
            return (Json.Get(value, key) as object[] ?? new object[0]).OfType<Dictionary<string, object>>();
        }

        private void Rebuild()
        {
            var view = View;
            View = UtilityView.Activity;
            Select(view);
        }

        private static TextBlock Text(string value, double size, string color)
        {
            return new TextBlock { Text = value, FontSize = size, Foreground = Palette.Color(color),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 3, 3, 5) };
        }

        private void Button(string caption, Action action)
        {
            AddButton(actionHost, caption, action);
        }

        private Button AddButton(Panel parent, string caption, Action action)
        {
            var button = new Button { Content = caption, Style = (Style)window.FindResource("TextButton"),
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 1, 0, 2) };
            button.Click += delegate { action(); };
            parent.Children.Add(button);
            return button;
        }

        internal void Tick(bool open, bool minimized, bool overview = false)
        {
            if (closed) return;
            var now = DateTime.UtcNow;
            bool detail = open && View == UtilityView.System;
            if ((overview || detail || spikeAlerts || minimized && Idle == UtilityView.System) && !systemBusy &&
                now - systemAt >= TimeSpan.FromSeconds(detail ? 2 : 8))
            {
                systemAt = now;
                systemBusy = true;
                var collectProcesses = detail || spikeAlerts && (cpuHigh >= 2 || memoryHigh >= 2);
                Run(() => readSystem(collectProcesses), (result, error) =>
                {
                    systemBusy = false;
                    systemUnavailable = result == null;
                    if (result != null)
                    {
                        if (!collectProcesses && system != null) result.Processes = system.Processes;
                        system = result;
                        cpuHigh = result.Cpu >= 90 ? Math.Min(4, cpuHigh + 1) : 0;
                        memoryHigh = result.Memory >= 90 ? Math.Min(4, memoryHigh + 1) : 0;
                        if (cpuHigh == 1) cpuSince = result.CheckedAt;
                        if (memoryHigh == 1) memorySince = result.CheckedAt;
                        if (cpuHigh == 0) acknowledged.Remove("cpu-spike");
                        if (memoryHigh == 0) acknowledged.Remove("memory-spike");
                    }
                });
            }
            if (watchUsage || open && View == UtilityView.Usage || minimized && Idle == UtilityView.Usage) RefreshUsage(false);
            if (watchRecovery || overview || open && View == UtilityView.Recovery) RefreshRecovery(false);
            if (open && View == UtilityView.Usage) Render();
            if (!watchBusy && now - watchAt >= TimeSpan.FromSeconds(20) && (services.Count != 0 || watchedProcesses.Count != 0))
            {
                watchAt = now;
                watchBusy = true;
                var targets = services.ToArray();
                var watched = new HashSet<string>(watchedProcesses, StringComparer.OrdinalIgnoreCase);
                Run(() =>
                {
                    CrashRecord hit = null;
                    try { hit = LocalMonitoring.LatestCrash(watched); }
                    catch (System.Diagnostics.Eventing.Reader.EventLogException) { }
                    catch (UnauthorizedAccessException) { }
                    return Tuple.Create(targets.Select(target => LocalMonitoring.Probe(target.Endpoint)).ToArray(), hit);
                }, (result, error) =>
                {
                    watchBusy = false;
                    if (result == null) return;
                    crash = result.Item2;
                    for (int i = 0; i < targets.Length; i++)
                    {
                        var target = targets[i];
                        target.CheckedAt = DateTime.UtcNow;
                        if (result.Item1[i])
                        {
                            if (target.Up == false) target.RecoveredAt = DateTime.UtcNow;
                            target.Up = true;
                            target.LastReachable = target.CheckedAt;
                            target.Failures = 0;
                            acknowledged.Remove("service:" + target.Endpoint);
                        }
                        else if (++target.Failures >= 2)
                        {
                            if (target.Up != false) target.DownSince = target.CheckedAt;
                            target.Up = false;
                            target.RecoveredAt = DateTime.MinValue;
                        }
                    }
                });
            }
        }

        private void RefreshUsage(bool force)
        {
            if (usageBusy || !force && DateTime.UtcNow - usageAt < TimeSpan.FromMinutes(5)) return;
            usageAt = DateTime.UtcNow;
            usageBusy = true;
            var path = executable;
            Render();
            Run(() => readUsage(path), (result, error) =>
            {
                usageBusy = false;
                usageProblem = result == null ? "Usage unavailable." : result.Problem;
                if (result != null && result.Problem == null) usage = result;
            });
        }

        private void RefreshRecovery(bool force)
        {
            if (recoveryBusy || !force && DateTime.UtcNow - recoveryAt < TimeSpan.FromMinutes(10)) return;
            recoveryAt = DateTime.UtcNow;
            recoveryBusy = true;
            Render();
            var receipt = backupReceipt;
            Run(() => readRecovery(receipt), (result, error) =>
            {
                recoveryBusy = false;
                recoveryUnavailable = result == null;
                if (result != null) recovery = result;
                if (result != null && result.UpdateRestart == false) acknowledged.Remove("update-restart");
            });
        }

        private void Run<T>(Func<T> work, Action<T, Exception> complete) where T : class
        {
            Task.Factory.StartNew(work).ContinueWith(task =>
            {
                if (window.Dispatcher.HasShutdownStarted) { var ignored = task.Exception; return; }
                window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (closed) { var ignored = task.Exception; return; }
                    complete(task.Status == TaskStatus.RanToCompletion ? task.Result : null, task.Exception);
                    Render();
                    changed();
                }));
            });
        }

        private void Render()
        {
            if (current == null) return;
            if (View == UtilityView.System)
            {
                footerCaption.Text = "Local Windows counters";
                footerAction.Content = "Task Manager ↗";
                current.Text = system == null ? systemUnavailable ? "System counters unavailable." : "Reading system counters…" :
                    systemUnavailable ? "Last good sample " + Checked(system.CheckedAt) : "";
                RenderFacts(OverviewSummary(UtilityView.System), delegate
                {
                    if (system == null) return;
                    var metrics = new UniformGrid { Columns = 3 };
                    facts.Children.Add(metrics);
                    Metric(metrics, "CPU", system.Cpu.HasValue ? SystemSnapshot.Percent(system.Cpu) : "Sampling…");
                    Metric(metrics, "Memory", SystemSnapshot.Percent(system.Memory));
                    Metric(metrics, system.Drive + " free", system.Free.HasValue ? SystemSnapshot.Size(system.Free.Value) : "Unavailable");
                });
                foreach (var label in serviceLabels)
                {
                    var item = label.Key;
                    label.Value.Text = item.Name + " · " + (item.Up == true ? "Reachable" : item.Up == false ? "Unavailable" : "Checking") +
                        "\n" + item.Endpoint + (item.Up == false ?
                        "\nDown since " + Checked(item.DownSince) + (item.LastReachable == DateTime.MinValue ?
                            " · Last reachable time unavailable" : " · Last reachable " + Checked(item.LastReachable)) :
                        item.RecoveredAt == DateTime.MinValue ? "" : "\nRecovered " + Checked(item.RecoveredAt));
                }
                if (processes != null && system != null && system.Processes != renderedProcesses &&
                    processControls.IsVisible && !processes.IsKeyboardFocusWithin) RenderProcesses();
            }
            else if (View == UtilityView.Usage)
            {
                current.Text = usage == null ? usageBusy ? "Reading Codex usage…" : usageProblem ?? "Open Codex to sign in." :
                    (usageProblem != null ? "Last good read " + Checked(usage.CheckedAt) + " · " + usageProblem :
                        usageBusy ? "Refreshing · " + Checked(usage.CheckedAt) : "");
                footerCaption.Text = usage == null ? "Codex allowance" : "Checked " + Checked(usage.CheckedAt);
                footerAction.Content = usage != null ? "Usage settings ↗" : usageProblem != null && usageProblem.Contains("executable") ?
                    "Select executable" : "Sign in to Codex ↗";
                RenderFacts(usage == null ? "" : usage.CheckedAt.Ticks + ":" + String.Join("|", usage.Windows.Select(
                    row => row.Reset.HasValue ? Countdown(row.Reset.Value) : "")), RenderUsageFacts);
            }
            else if (View == UtilityView.Recovery)
            {
                current.Text = recoveryBusy ? "Checking recovery…" : recovery == null ? "Recovery status unavailable." :
                    recoveryUnavailable ? "Last good read " + Checked(recovery.CheckedAt) : "";
                footerCaption.Text = recovery == null ? "Windows recovery" : "Checked " + Checked(recovery.CheckedAt);
                footerAction.Content = "Backup source";
                RenderFacts(recovery == null ? "" : recovery.CheckedAt.Ticks.ToString(), delegate
                {
                    Fact("Windows Update", RestartStatus(), "Windows Update ↗", () => Launch("ms-settings:windowsupdate"),
                        recovery != null && recovery.UpdateRestart == true ? "#E1B878" : "#AAB1BE");
                    Fact("Restore points", recovery == null ? "Status unavailable" :
                        recovery.RestorePoint.HasValue ? Checked(recovery.RestorePoint.Value) + " · " + recovery.Description : recovery.RestoreStatus,
                        "System Protection ↗", () => Launch("SystemPropertiesProtection.exe"));
                    Fact("Backups", recovery == null ? "Status unavailable" : recovery.BackupStatus,
                        "Backup settings ↗", () => Launch("ms-settings:backup"));
                });
            }
            current.Visibility = current.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private sealed class ProcessRow
        {
            internal ProcessSample Sample;
            internal ProcessSample[] Members;
            internal string Group;
            internal bool Child, Expanded;
            internal bool Exited;
            public string Key { get { return Sample == null ? "group:" + Group : Sample.Id + ":" + Sample.Started.Ticks; } }
            public string Name { get { return (Child ? "↳  " : "") + (Sample == null ? Group : Sample.Name) + (Exited ? " · Exited" : ""); } }
            public string Marker { get { return Sample != null ? "" : Expanded ? "⌄" : "›"; } }
            public string Description { get { return Sample == null ? Members.Length + " processes" : "PID " + Sample.Id; } }
            internal double? CpuTotal { get { return Sample != null ? Sample.Cpu : Members.Any(item => item.Cpu.HasValue) ? Members.Sum(item => item.Cpu) : null; } }
            internal long MemoryTotal { get { return Sample != null ? Sample.Memory : Members.Sum(item => item.Memory); } }
            public string Cpu { get { return Exited || !CpuTotal.HasValue ? "—" : SystemSnapshot.Percent(CpuTotal); } }
            public string Memory { get { return Exited ? "—" : SystemSnapshot.Size(MemoryTotal); } }
        }

        private ListView Table(string name, double height)
        {
            var list = new ListView { Margin = new Thickness(3, 2, 3, 4), MaxHeight = height,
                Background = Brushes.Transparent, Foreground = Palette.Color("#EEF0F4"), BorderThickness = new Thickness(0),
                ItemContainerStyle = (Style)window.FindResource("DotTableRow"),
                View = new GridView { AllowsColumnReorder = false, ColumnHeaderContainerStyle = (Style)window.FindResource("DotTableHeader") } };
            list.Resources[typeof(ScrollBar)] = window.FindResource("SlimBar");
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            System.Windows.Automation.AutomationProperties.SetName(list, name);
            return list;
        }

        private void AddProcessColumn(GridView table, string label, string property, double width, string template)
        {
            var header = new GridViewColumnHeader { Content = label + (processSort == property ? " ↓" : ""), Tag = label };
            header.Click += delegate
            {
                processSort = property;
                foreach (var column in table.Columns.Select(item => (GridViewColumnHeader)item.Header))
                    column.Content = (string)column.Tag + (column == header ? (property == "Name" ? " ↑" : " ↓") : "");
                RenderProcesses();
            };
            table.Columns.Add(new GridViewColumn { Header = header, Width = width, CellTemplate = template == null
                ? TableText(property, TextAlignment.Right) : (DataTemplate)window.FindResource(template) });
            if (template == null) header.HorizontalContentAlignment = HorizontalAlignment.Right;
        }

        private static DataTemplate TableText(string property, TextAlignment alignment)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(property));
            text.SetBinding(FrameworkElement.ToolTipProperty, new Binding(property));
            text.SetValue(TextBlock.TextAlignmentProperty, alignment);
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            return new DataTemplate { VisualTree = text };
        }

        private void ToggleProcesses(ProcessRow row)
        {
            if (!expandedProcesses.Add(row.Group)) expandedProcesses.Remove(row.Group);
            RenderProcesses();
        }

        private void RenderProcesses()
        {
            if (system == null) return;
            renderedProcesses = system.Processes;
            var selected = processSelection;
            var key = selected == null ? null : selected.Key;
            var list = processes.IsKeyboardFocusWithin;
            IEnumerable<ProcessRow> groups = system.Processes.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => new ProcessRow { Group = group.Key, Members = group.ToArray(),
                    Sample = group.Count() == 1 ? group.First() : null, Expanded = expandedProcesses.Contains(group.Key) });
            if (processSort == "Cpu") groups = groups.OrderByDescending(item => item.CpuTotal).ThenByDescending(item => item.MemoryTotal);
            else if (processSort == "Name") groups = groups.OrderBy(item => item.Group, StringComparer.OrdinalIgnoreCase);
            else groups = groups.OrderByDescending(item => item.MemoryTotal);
            var rows = new List<ProcessRow>();
            foreach (var group in groups.Take(30))
            {
                rows.Add(group);
                if (group.Sample == null && group.Expanded)
                    rows.AddRange(group.Members.OrderByDescending(item => item.Cpu).ThenByDescending(item => item.Memory)
                        .Select(item => new ProcessRow { Group = group.Group, Sample = item, Child = true }));
            }
            if (selected != null && selected.Sample != null && !rows.Any(row => row.Key == key))
            {
                var live = system.Processes.FirstOrDefault(row => row.Id == selected.Sample.Id && row.Started == selected.Sample.Started);
                if (live == null || !rows.Any(row => row.Sample == null && String.Equals(row.Group, selected.Group, StringComparison.OrdinalIgnoreCase)))
                    rows.Insert(0, new ProcessRow { Group = selected.Group, Sample = live ?? selected.Sample, Exited = live == null });
            }
            processes.ItemsSource = rows;
            processes.SelectedItem = rows.FirstOrDefault(row => String.Equals(row.Key, key, StringComparison.OrdinalIgnoreCase)) ??
                (selected == null ? null : rows.FirstOrDefault(row => String.Equals(row.Group, selected.Group, StringComparison.OrdinalIgnoreCase))) ?? rows.FirstOrDefault();
            if (list && processes.SelectedItem != null) processes.ScrollIntoView(processes.SelectedItem);
        }

        private void RenderFacts(string key, Action render)
        {
            if (key == renderedFacts) return;
            renderedFacts = key;
            facts.Children.Clear();
            render();
        }

        private static string Checked(DateTime time) { return time.ToLocalTime().ToString("g"); }

        internal string OverviewSummary(UtilityView view)
        {
            if (view == UtilityView.System)
                return system == null ? systemUnavailable ? "Counters unavailable" : "Reading system counters…" :
                    (system.Cpu.HasValue ? "CPU " + SystemSnapshot.Percent(system.Cpu) + " · " : "") +
                    "RAM " + SystemSnapshot.Percent(system.Memory) +
                    (system.Free.HasValue ? " · " + SystemSnapshot.Size(system.Free.Value) + " free" : "") +
                    (systemUnavailable ? " · Last sample" : "");
            if (view == UtilityView.Usage)
            {
                var limit = usage == null ? null : usage.Windows.OrderByDescending(row => row.Used).FirstOrDefault();
                if (limit == null) return usageBusy ? "Reading Codex usage…" : usageProblem ?? "Open to check allowances";
                return limit.Window + " · " + (100 - limit.Used).ToString("0") + "% left" +
                    (usageProblem != null || DateTime.UtcNow - usage.CheckedAt >= TimeSpan.FromMinutes(15) ? " · Last read" :
                        usage.SavedResets.HasValue ? " · " + usage.SavedResets + (usage.SavedResets == 1 ? " saved reset" : " saved resets") :
                        limit.Reset.HasValue ? " · " + Countdown(limit.Reset.Value) : "");
            }
            if (recovery == null) return recoveryBusy ? "Checking Windows recovery…" : "Open to check recovery";
            if (recoveryUnavailable) return RestartStatus() + " · Last read";
            if (recovery.BackupRecordedAt.HasValue)
            {
                var date = recovery.BackupRecordedAt.Value.ToLocalTime().Date;
                var label = date == DateTime.Today ? "today" : date == DateTime.Today.AddDays(-1) ? "yesterday" : date.ToString("MMM d");
                return (recovery.BackupIsSnapshot ? "Snapshot " : "Backup ") + label +
                    (recovery.UpdateRestart == true ? " · Restart pending" : "");
            }
            return RestartStatus() + (recovery.RestorePoint.HasValue ?
                " · Restore point " + recovery.RestorePoint.Value.ToLocalTime().ToString("MMM d") : "");
        }

        private string RestartStatus()
        {
            return recovery == null || !recovery.UpdateRestart.HasValue ? "Restart status unavailable" :
                recovery.UpdateRestart.Value ? "Restart pending" : "No restart reported";
        }

        private void Metric(Panel parent, string name, string value)
        {
            var content = new StackPanel();
            content.Children.Add(Text(name, 11, "#ACB4C0"));
            content.Children.Add(Text(value, 20, "#E9ECF2"));
            var tile = new Border { Margin = new Thickness(3, 1, 3, 3), Padding = new Thickness(2, 1, 2, 0), Child = content };
            parent.Children.Add(tile);
        }

        private void Fact(string name, string detail, string command = null, Action action = null, string tone = "#AAB1BE")
        {
            var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 2, 0, 2) };
            if (command != null)
            {
                var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(actions, Dock.Right);
                AddButton(actions, command, action);
                row.Children.Add(actions);
            }
            var labels = new StackPanel();
            var title = Text(name, 13, "#E9ECF2");
            title.FontWeight = FontWeights.SemiBold;
            labels.Children.Add(title);
            labels.Children.Add(Text(detail, 11, tone));
            row.Children.Add(labels);
            facts.Children.Add(new Border { BorderBrush = Palette.Color("#24FFFFFF"), BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 3, 0, 3), Child = row });
        }

        private void RenderUsageFacts()
        {
            if (usage == null) return;
            bool showNames = usage.Windows.Select(row => row.Name).Distinct().Count() > 1;
            foreach (var row in usage.Windows)
            {
                var label = (showNames ? row.Name + " · " : "") + row.Window;
                var allowance = new DockPanel { Margin = new Thickness(3, 6, 3, 1) };
                var remaining = Text((100 - row.Used).ToString("0") + "% left", 13, "#EEF0F4");
                remaining.FontWeight = FontWeights.SemiBold;
                DockPanel.SetDock(remaining, Dock.Right);
                allowance.Children.Add(remaining);
                var labelText = Text(label + " allowance", 13, "#EEF0F4");
                labelText.FontWeight = FontWeights.SemiBold;
                allowance.Children.Add(labelText);
                facts.Children.Add(allowance);
                var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 100 - row.Used, Height = 4,
                    Margin = new Thickness(6, 0, 6, 3), BorderThickness = new Thickness(0), Background = Palette.Color("#35383E"),
                    Foreground = Palette.Color(row.Used >= 90 ? "#F0BF80" : "#9DB7DC"), Focusable = false };
                System.Windows.Automation.AutomationProperties.SetName(bar, label + " remaining percent");
                facts.Children.Add(bar);
                var reset = Text(row.Reset.HasValue ? Countdown(row.Reset.Value) + " · " + Checked(row.Reset.Value) : "Reset time unavailable", 11, "#AAB1BE");
                reset.Margin = new Thickness(6, 2, 6, 6);
                facts.Children.Add(reset);
            }
            if (usage.Windows.Length == 0) Fact("Allowances", "Window details unavailable");
            Fact("Saved resets", (usage.SavedResets.HasValue ? usage.SavedResets + " available" : "Count unavailable") +
                (usage.EarliestExpiry.HasValue ? " · Earliest " + (usage.ExpiryDetailsIncomplete ? "reported " : "") +
                    "expiry " + Checked(usage.EarliestExpiry.Value) : ""), "View resets", () => ShowCredits(null));
            if (usage.LatestUsageDay.HasValue)
            {
                var day = usage.LatestUsageDay.Value.ToString("MMM d");
                Fact("Token history", day + " · " + Tokens(usage.DailyTokens) + "\n7 days through " + day + " · " +
                    Tokens(usage.WeeklyTokens) + (usage.UsageDays == 7 ? "" : " · " + usage.UsageDays + " days reported"));
            }
            else Fact("Token history", "Unavailable");
        }

        private void ShowCredits(DateTime? target)
        {
            if (usage == null) return;
            PushDetail();
            status.Text = "Saved resets";
            var credits = usage.CreditExpiries;
            if (credits.Length == 0) resultActions.Children.Add(Text("No individual expiry details reported.", 12, "#ACB4C0"));
            else if (target.HasValue && !credits.Contains(target))
                resultActions.Children.Add(Text("That reset no longer appears in the available list.", 12, "#ACB4C0"));
            for (var i = 0; i < credits.Length; i++)
            {
                var expiry = credits[i];
                var detail = Text("Saved reset " + (i + 1) + " · " + (expiry.HasValue ? "Expires " + Checked(expiry.Value) :
                    "Expiry unavailable"), 13, target.HasValue && target == expiry ? "#F0BF80" : "#E9ECF2");
                resultActions.Children.Add(detail);
            }
            if (usage.ExpiryDetailsIncomplete) resultActions.Children.Add(Text("Some expiry details were unavailable.", 11, "#ACB4C0"));
        }

        internal bool TryIdleStatus(out string title, out string detail)
        {
            title = Name(Idle);
            detail = "";
            if (Idle == UtilityView.System && system != null && !systemUnavailable &&
                DateTime.UtcNow - system.CheckedAt < TimeSpan.FromSeconds(25))
            {
                detail = "CPU " + SystemSnapshot.Percent(system.Cpu) + " · RAM " + SystemSnapshot.Percent(system.Memory);
                return true;
            }
            if (Idle == UtilityView.Usage && usage != null && usageProblem == null && DateTime.UtcNow - usage.CheckedAt < TimeSpan.FromMinutes(15))
            {
                var limit = usage.Windows.OrderByDescending(row => row.Used).FirstOrDefault();
                if (limit == null) return false;
                title = limit.Window + " allowance";
                detail = (100 - limit.Used).ToString("0") + "% left" + (limit.Reset.HasValue ? " · " + Countdown(limit.Reset.Value) : "");
                return true;
            }
            return false;
        }

        private static string Tokens(long? tokens) { return tokens.HasValue ? tokens.Value.ToString("N0") + " tokens" : "Unavailable"; }
        private static string Countdown(DateTime reset)
        {
            var left = reset - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return "reset time reached";
            if (left.TotalDays >= 1) return "resets in " + (int)left.TotalDays + "d " + left.Hours + "h";
            if (left.TotalHours >= 1) return "resets in " + (int)left.TotalHours + "h " + left.Minutes + "m";
            return "resets in " + Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)) + "m";
        }

        private void ChooseCodex()
        {
            var chooser = new OpenFileDialog { Filter = "Codex executable (codex.exe)|codex.exe", CheckFileExists = true };
            if (!Pick(chooser)) return;
            executable = chooser.FileName;
            Save();
            RefreshUsage(true);
        }

        private void ChooseBackupReceipt()
        {
            var chooser = new OpenFileDialog { Filter = "Backup status or restic snapshots (*.json)|*.json", CheckFileExists = true };
            if (!Pick(chooser)) return;
            backupReceipt = chooser.FileName;
            Save();
            RefreshRecovery(true);
        }

        private ProcessSample SelectedProcess()
        {
            var row = processes == null ? null : processes.SelectedItem as ProcessRow;
            return row == null ? null : row.Sample;
        }

        private void InspectProcess()
        {
            var row = processes == null ? null : processes.SelectedItem as ProcessRow;
            if (row == null) return;
            if (row.Sample != null) InspectProcess(row.Sample);
            else if (!row.Expanded) ToggleProcesses(row);
            else if (processes.SelectedIndex + 1 < processes.Items.Count) processes.SelectedIndex++;
        }

        private void InspectProcess(ProcessSample match)
        {
            Detail(() =>
            {
                string path = "Executable path unavailable";
                try
                {
                    using (var process = System.Diagnostics.Process.GetProcessById(match.Id))
                        if (process.StartTime.ToUniversalTime() == match.Started) path = process.MainModule.FileName;
                        else return "The original process has exited.";
                }
                catch (ArgumentException) { return "The process has exited."; }
                catch (System.ComponentModel.Win32Exception) { return match.Name + " · PID " + match.Id + "\nWindows did not grant access to verify this process."; }
                catch (InvalidOperationException) { return "The process has exited."; }
                var ports = WindowsDiagnostics.Ports().Where(row => row.ProcessId == match.Id)
                    .Select(row => row.Protocol + " " + row.Address + " · " + row.Number).ToArray();
                var parents = WindowsDiagnostics.Parents(match);
                return match.Name + " · PID " + match.Id + "\n" + path +
                    "\n\nParent chain\n" + (parents.Length == 0 ? "No live parent verified" : String.Join("\n", parents)) +
                    "\n\nBound ports\n" + (ports.Length == 0 ? "None reported" : String.Join("\n", ports));
            }, match.Name + " · PID " + match.Id);
            var actions = new WrapPanel();
            resultActions.Children.Add(actions);
            AddButton(actions, "Check for a hang", () => Detail(() => ProcessDiagnostics.WaitChain(match), match.Name + " · Wait chain"));
            AddButton(actions, "Watch for crashes", () => WatchProcess(match));
        }

        private void InspectWait()
        {
            var match = SelectedProcess();
            if (match != null) Detail(() => ProcessDiagnostics.WaitChain(match));
        }

        private void WatchProcess()
        {
            var match = SelectedProcess();
            if (match == null) return;
            WatchProcess(match);
        }

        private void WatchProcess(ProcessSample match)
        {
            var name = match.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? match.Name : match.Name + ".exe";
            if (watchedProcesses.Add(name)) status.Text = "Watching for recorded crashes of " + name + ". Select again to stop.";
            else
            {
                watchedProcesses.Remove(name);
                if (crash != null && crash.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) crash = null;
                status.Text = "Stopped watching " + name + ".";
            }
            watchAt = DateTime.MinValue;
            Save();
        }

        private void FileUsers()
        {
            var chooser = new OpenFileDialog { CheckFileExists = true };
            if (!Pick(chooser)) return;
            PushDetail();
            var owner = resultActions;
            owner.Children.Clear();
            status.Text = "Checking file usage…";
            Run(() => ProcessDiagnostics.FileUsers(chooser.FileName), (result, error) =>
            {
                if (owner != resultActions) return;
                status.Text = result == null ? "File usage unavailable." : result.Message;
                if (result == null) return;
                foreach (var process in result.Owners)
                    AddButton(owner, process.Name + " · PID " + process.Id, () => InspectProcess(process));
            });
        }

        private bool Pick(OpenFileDialog chooser)
        {
            DialogOpen = true;
            try { return chooser.ShowDialog(Window.GetWindow(body) ?? window) == true; }
            finally { DialogOpen = false; }
        }

        private void ConfigureServices(string selected = null)
        {
            resultActions.Children.Clear();
            serviceLabels.Clear();
            var visible = services.Where(item => selected == null || item.Endpoint == selected).ToArray();
            if (visible.Length == 0) resultActions.Children.Add(Text(selected == null ? "No local services watched." :
                "This service is no longer watched.", 12, "#ACB4C0"));
            foreach (var item in visible)
            {
                var row = new DockPanel();
                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(actions, Dock.Right);
                if (File.Exists(item.Log)) AddButton(actions, "Open log", () => Launch(item.Log));
                AddButton(actions, "Remove", delegate { services.Remove(item); Save(); ConfigureServices(selected); });
                row.Children.Add(actions);
                var label = Text("", 12, "#D4D8E0");
                serviceLabels[item] = label;
                row.Children.Add(label);
                resultActions.Children.Add(row);
            }
            if (selected == null) AddButton(resultActions, "Add a local service", ShowServiceForm);
            Render();
        }

        private void ShowServiceForm()
        {
            PushDetail();
            status.Text = "Add a local service";
            var endpoint = new TextBox { Text = "http://127.0.0.1:5173", Margin = new Thickness(3, 0, 3, 4) };
            var name = new TextBox { Text = "", Margin = new Thickness(3, 0, 3, 4) };
            var log = new TextBox { Margin = new Thickness(3, 0, 3, 4) };
            resultActions.Children.Add(Text("Loopback address", 11, "#ACB4C0"));
            resultActions.Children.Add(endpoint);
            resultActions.Children.Add(Text("Label", 11, "#ACB4C0"));
            resultActions.Children.Add(name);
            resultActions.Children.Add(Text("Optional local log file", 11, "#ACB4C0"));
            resultActions.Children.Add(log);
            AddButton(resultActions, "Add service", delegate
            {
                var address = endpoint.Text.Trim();
                if (services.Count >= 8 || !LocalMonitoring.ValidEndpoint(address) || services.Any(row => row.Endpoint == address))
                {
                    status.Text = "Use a unique loopback TCP or HTTP(S) address. Up to eight services.";
                    return;
                }
                services.Add(new WatchedService { Endpoint = address, Name = String.IsNullOrWhiteSpace(name.Text) ? address : Json.Clean(name.Text, 60),
                    Log = File.Exists(log.Text) && Path.IsPathRooted(log.Text) ? log.Text : "" });
                watchAt = DateTime.MinValue;
                Save();
                GoBack();
                ConfigureServices();
            });
            endpoint.Focus();
        }

        private void ShowToolchain()
        {
            PushDetail();
            status.Text = "Resolve a PowerShell command";
            var command = new TextBox { Text = "python", Margin = new Thickness(3, 3, 3, 4) };
            var shell = new ComboBox { ItemsSource = new[] { "Windows PowerShell", "PowerShell 7" }, SelectedIndex = 0,
                Margin = new Thickness(3, 3, 3, 4) };
            resultActions.Children.Add(command);
            resultActions.Children.Add(shell);
            AddButton(resultActions, "Resolve command", delegate
            {
                var name = command.Text.Trim();
                var modern = shell.SelectedIndex == 1;
                Detail(() => ToolchainReader.Resolve(name, modern));
            });
        }

        private void ReviewStartup()
        {
            PushDetail();
            var previous = startupBaseline;
            var target = status;
            var actions = resultActions;
            actions.Children.Clear();
            status.Text = "Reading startup sources…";
            Run(LocalMonitoring.Startup, (reading, error) =>
            {
                if (target != status) return;
                if (reading == null) { status.Text = "Windows startup sources could not be read."; return; }
                var entries = reading.Entries;
                var keys = new HashSet<string>((previous ?? new StartupEntry[0]).Select(row => row.Key), StringComparer.OrdinalIgnoreCase);
                var added = entries.Where(row => !keys.Contains(row.Key)).ToArray();
                status.Text = previous == null ? entries.Length + " startup entries. Save a baseline to compare later." :
                    added.Length == 0 ? "No new startup entries since your last review." :
                    String.Join("\n", added.Select(row => row.Name + " · " + row.Source));
                if (reading.Unavailable.Length != 0)
                    status.Text += "\nSome sources could not be read · " + String.Join(", ", reading.Unavailable);
                foreach (var item in added.Where(row => Directory.Exists(row.Source)).Take(20))
                    AddButton(actions, "Open " + item.Name + " location", () => Launch(item.Source));
                AddButton(actions, "Mark startup reviewed", delegate
                {
                    startupBaseline = reading.Unavailable.Length == 0 || previous == null ? entries :
                        previous.Concat(entries).GroupBy(row => row.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.Last()).ToArray();
                    Save();
                    status.Text = "Startup baseline saved.";
                });
                AddButton(actions, "Windows Startup Apps", () => Launch("ms-settings:startupapps"));
                AddButton(actions, "Task Scheduler", () => Launch("taskschd.msc"));
            });
        }

        internal UtilityNotice Notice()
        {
            var down = services.FirstOrDefault(item => item.Up == false && !acknowledged.Contains("service:" + item.Endpoint));
            if (down != null) return new UtilityNotice { Key = "service:" + down.Endpoint, Title = down.Name,
                Detail = "Local service unavailable", View = UtilityView.System, Target = down.Endpoint };
            if (crash != null && DateTime.UtcNow - crash.When < TimeSpan.FromHours(6) && !acknowledged.Contains("crash:" + crash.Id))
                return new UtilityNotice { Key = "crash:" + crash.Id, Title = crash.Name, Detail = "Windows recorded a crash", View = UtilityView.System };
            if (watchUsage && usage != null && usageProblem == null && DateTime.UtcNow - usage.CheckedAt < TimeSpan.FromMinutes(15) &&
                usage.EarliestExpiry.HasValue && usage.EarliestExpiry > DateTime.UtcNow &&
                usage.EarliestExpiry.Value - DateTime.UtcNow < TimeSpan.FromDays(1) && !acknowledged.Contains("expiry:" + usage.EarliestExpiry.Value.Ticks))
                return new UtilityNotice { Key = "expiry:" + usage.EarliestExpiry.Value.Ticks, Title = "Saved reset expiring",
                    Detail = Checked(usage.EarliestExpiry.Value), View = UtilityView.Usage, Expiry = usage.EarliestExpiry };
            if (watchRecovery && recovery != null && recovery.UpdateRestart == true &&
                DateTime.UtcNow - recovery.CheckedAt < TimeSpan.FromMinutes(30) && !acknowledged.Contains("update-restart"))
                return new UtilityNotice { Key = "update-restart", Title = "Windows Update",
                    Detail = "Restart pending", View = UtilityView.Recovery };
            var recovered = services.FirstOrDefault(item => item.Up == true &&
                DateTime.UtcNow - item.RecoveredAt < TimeSpan.FromMinutes(2) &&
                !acknowledged.Contains("service-up:" + item.Endpoint + ":" + item.RecoveredAt.Ticks));
            if (recovered != null) return new UtilityNotice {
                Key = "service-up:" + recovered.Endpoint + ":" + recovered.RecoveredAt.Ticks,
                Title = recovered.Name, Detail = "Local service back online", View = UtilityView.System, Target = recovered.Endpoint };
            if (spikeAlerts && system != null && DateTime.UtcNow - system.CheckedAt < TimeSpan.FromSeconds(15))
            {
                bool cpu = cpuHigh >= 4 && system.CheckedAt - cpuSince >= TimeSpan.FromSeconds(20) && !acknowledged.Contains("cpu-spike");
                bool memory = memoryHigh >= 4 && system.CheckedAt - memorySince >= TimeSpan.FromSeconds(20) && !acknowledged.Contains("memory-spike");
                if (cpu || memory)
                {
                    var largest = cpu ? system.Processes.Where(row => row.Cpu.HasValue).OrderByDescending(row => row.Cpu).FirstOrDefault() :
                        system.Processes.OrderByDescending(row => row.Memory).FirstOrDefault();
                    return new UtilityNotice { Key = cpu ? "cpu-spike" : "memory-spike", Title = cpu ? "High CPU usage" : "High memory usage",
                        Detail = largest == null ? "Above 90% for several samples" : largest.Name + " · " +
                            (cpu ? SystemSnapshot.Percent(largest.Cpu) + " CPU" : SystemSnapshot.Size(largest.Memory) + " working set"),
                        View = UtilityView.System, Process = largest };
                }
            }
            return null;
        }

        internal void OpenNotice(UtilityNotice notice)
        {
            acknowledged.Add(notice.Key);
            if (notice.Key.StartsWith("service:", StringComparison.Ordinal) ||
                notice.Key.StartsWith("service-up:", StringComparison.Ordinal))
            {
                SelectSystemSection("Services");
                PushDetail();
                status.Text = notice.Title;
                ConfigureServices(notice.Target);
            }
            if (notice.Key.StartsWith("expiry:", StringComparison.Ordinal)) ShowCredits(notice.Expiry);
            if (notice.Process != null)
            {
                SelectSystemSection("Processes");
                InspectProcess(notice.Process);
            }
            if (notice.Key == "update-restart")
            {
                PushDetail();
                status.Text = "Windows Update · " + RestartStatus();
                AddButton(resultActions, "Open Windows Update", () => Launch("ms-settings:windowsupdate"));
            }
            if (notice.Key.StartsWith("crash:", StringComparison.Ordinal) && crash != null)
            {
                ResetDetails();
                PushDetail();
                var record = crash;
                status.Text = record.Name + " crashed · " + record.When.ToLocalTime().ToString("g") +
                    "\nApplication Error 1000 · Record " + record.Id;
                AddButton(resultActions, "Open recorded crash", delegate
                {
                    var target = status;
                    var folder = Path.Combine(Path.GetDirectoryName(settingsPath), "crash-records");
                    Run(() => LocalMonitoring.ExportCrash(record, folder), (path, error) =>
                    {
                        if (target != status) return;
                        if (path == null) { status.Text = "Windows could not export that crash record."; return; }
                        Launch(path);
                    });
                });
            }
        }

        private sealed class PortRow
        {
            internal LocalPort Port;
            internal ProcessSample Process;
            public string Address { get { return (Port.Address.Contains(":") ? "[" + Port.Address + "]" : Port.Address) + ":" + Port.Number; } }
            public string Protocol { get { return Port.Protocol; } }
            public string Owner { get { return Process == null ? "PID " + Port.ProcessId : Process.Name; } }
        }

        private static PortRow[] ReadPortRows()
        {
            var ports = WindowsDiagnostics.Ports();
            var owners = new Dictionary<int, ProcessSample>();
            foreach (var id in ports.Select(port => port.ProcessId).Distinct())
            {
                try
                {
                    using (var process = System.Diagnostics.Process.GetProcessById(id))
                    {
                        var owner = new ProcessSample { Id = id, Name = process.ProcessName };
                        owners[id] = owner;
                        owner.Started = process.StartTime.ToUniversalTime();
                    }
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return ports.Select(port =>
            {
                ProcessSample process;
                owners.TryGetValue(port.ProcessId, out process);
                return new PortRow { Port = port, Process = process };
            }).ToArray();
        }

        private void ShowPorts()
        {
            resultActions.Children.Clear();
            var filter = new TextBox { MaxLength = 5, Width = 80, Height = 24,
                Style = (Style)window.FindResource("DotPortFilter") };
            System.Windows.Automation.AutomationProperties.SetName(filter, "Filter by local port");
            var toolbar = new DockPanel { Margin = new Thickness(5, 1, 6, 4) };
            DockPanel.SetDock(filter, Dock.Right);
            toolbar.Children.Add(filter);
            var label = Text("Filter by port", 11, "#AAB1BE");
            label.VerticalAlignment = VerticalAlignment.Center;
            toolbar.Children.Add(label);
            resultActions.Children.Add(toolbar);
            var list = Table("Local endpoints", 132);
            var table = (GridView)list.View;
            foreach (var column in new[] {
                new { Label = "Local address", Field = "Address", Width = 153 },
                new { Label = "Protocol", Field = "Protocol", Width = 58 },
                new { Label = "Owner", Field = "Owner", Width = 98 }
            })
                table.Columns.Add(new GridViewColumn { Header = column.Label, Width = column.Width,
                    CellTemplate = TableText(column.Field, TextAlignment.Left) });
            resultActions.Children.Add(list);
            var caption = Text("Select an endpoint to see its owner.", 11, "#AAB1BE");
            resultActions.Children.Add(caption);
            Action<PortRow> inspect = row =>
            {
                if (row == null) return;
                if (row.Process != null && row.Process.Started != DateTime.MinValue) InspectProcess(row.Process);
                else caption.Text = "Windows could not verify the owner · PID " + row.Port.ProcessId;
            };
            list.PreviewMouseLeftButtonUp += delegate(object sender, MouseButtonEventArgs args)
            {
                var item = ItemsControl.ContainerFromElement(list, args.OriginalSource as DependencyObject) as ListViewItem;
                if (item != null) inspect(item.Content as PortRow);
            };
            list.PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key != Key.Enter) return;
                inspect(list.SelectedItem as PortRow);
                args.Handled = true;
            };
            var owner = resultActions;
            status.Text = "Reading bound TCP and UDP endpoints…";
            Run(ReadPortRows, (ports, error) =>
            {
                if (owner != resultActions || !owner.Children.Contains(list)) return;
                status.Text = "";
                if (ports == null) { caption.Text = "Port information unavailable."; return; }
                Action render = delegate
                {
                    var query = filter.Text.Trim();
                    var shown = ports.Where(row => row.Port.Number.ToString().StartsWith(query, StringComparison.Ordinal)).ToArray();
                    list.ItemsSource = shown;
                    caption.Text = shown.Length == 0 ? "No matching endpoints." : "Select an endpoint to see its owner.";
                };
                filter.TextChanged += delegate { render(); };
                render();
            });
        }

        private void ScanFolder()
        {
            using (var chooser = new System.Windows.Forms.FolderBrowserDialog())
            {
                DialogOpen = true;
                try { if (chooser.ShowDialog() != System.Windows.Forms.DialogResult.OK) return; }
                finally { DialogOpen = false; }
                var path = chooser.SelectedPath;
                PushDetail();
                var owner = resultActions;
                owner.Children.Clear();
                status.Text = "Scanning folder sizes…";
                var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                AddButton(owner, "Cancel scan", delegate
                {
                    try { deadline.Cancel(); }
                    catch (ObjectDisposedException) { }
                });
                Run(() =>
                {
                    using (deadline)
                        return WindowsDiagnostics.FolderSizes(path, deadline.Token);
                }, (scan, error) =>
                {
                    if (owner != resultActions) return;
                    owner.Children.Clear();
                    status.Text = scan == null ? "Scan unavailable." : "Logical size · " + path +
                        (scan.Incomplete ? "\nPartial scan · stopped early" : "") +
                        (scan.Skipped > 0 ? "\nUnreadable folders · " + scan.Skipped : "") +
                        (scan.Links > 0 ? "\nLinks skipped · " + scan.Links : "") +
                        (scan.Rows.Length == 0 ? "\nNo readable files." : "");
                    if (scan == null) return;
                    foreach (var row in scan.Rows)
                        AddButton(owner, Path.GetFileName(row.Key) + " · " + SystemSnapshot.Size(row.Value), () =>
                            Launch(Directory.Exists(row.Key) ? row.Key : Path.GetDirectoryName(row.Key)));
                });
            }
        }

        private void Detail(Func<string> read, string heading = null)
        {
            PushDetail();
            var target = status;
            resultActions.Children.Clear();
            target.Text = (heading == null ? "" : heading + "\n") + "Reading…";
            Run(read, (result, error) =>
            {
                if (target == status) target.Text = result ?? "This information is unavailable.";
            });
        }

        private void PushDetail()
        {
            var oldStatus = status;
            var oldActions = resultActions;
            var oldServiceLabels = serviceLabels.ToArray();
            var focus = Keyboard.FocusedElement as UIElement;
            var scroll = (ScrollViewer)window.FindName("UtilityScroll");
            var offset = scroll.VerticalOffset;
            body.Children.Remove(oldStatus);
            body.Children.Remove(oldActions);
            var newStatus = Text("", 13, "#E9ECF2");
            var newActions = new StackPanel();
            body.Children.Add(status = newStatus);
            body.Children.Add(resultActions = newActions);
            foreach (var area in new[] { facts, navigation, controls }.Where(area => area != null)) area.Visibility = Visibility.Collapsed;
            scroll.ScrollToTop();
            back.Push(delegate
            {
                body.Children.Remove(newStatus);
                body.Children.Remove(newActions);
                body.Children.Add(status = oldStatus);
                body.Children.Add(resultActions = oldActions);
                serviceLabels.Clear();
                foreach (var entry in oldServiceLabels) serviceLabels.Add(entry.Key, entry.Value);
                var visibility = back.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                foreach (var area in new[] { facts, navigation, controls }.Where(area => area != null)) area.Visibility = visibility;
                scroll.ScrollToVerticalOffset(offset);
                if (focus != null && focus.IsVisible) focus.Focus();
            });
        }

        internal bool GoBack()
        {
            if (back.Count == 0) return false;
            back.Pop()();
            return true;
        }

        internal void ResetDetails()
        {
            while (GoBack()) { }
        }

        private void Launch(string path, string arguments = "")
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path, arguments) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { if (status != null) status.Text = "Windows could not open this destination."; }
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
                File.WriteAllText(settingsPath, new JavaScriptSerializer().Serialize(new { idle = Idle.ToString(),
                    codexExecutable = executable, backupReceipt = backupReceipt, services = services, watchedProcesses = watchedProcesses.ToArray(),
                    spikeAlerts = spikeAlerts, watchUsage = watchUsage, watchRecovery = watchRecovery,
                    startupBaseline = startupBaseline }));
            }
            catch (IOException) { if (status != null) status.Text = "Could not save utility settings."; }
            catch (UnauthorizedAccessException) { if (status != null) status.Text = "Utility settings are read-only."; }
        }
    }
}
