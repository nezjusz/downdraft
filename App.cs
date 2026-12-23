using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

[DataContract]
class Settings
{
    [DataMember] public string Folder;
    [DataMember] public int Limit = 3;
    [DataMember] public int Connections; // 0: not chosen yet
    [DataMember] public bool NoScan;
    [DataMember] public string[] Engines; // null: every engine found
}

static class App
{
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("shell32", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern string SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token);

    static Window window;
    static ObservableCollection<Download> items = new ObservableCollection<Download>();
    static Settings settings;
    static ListBox tabs, list;
    static string listPath, settingsPath;

    /// Optional argument: a folder for the files, the saved list and the settings, instead of the user's own.
    [STAThread]
    static void Main(string[] args)
    {
        Shell.Harden();
        if (args.Length == 1 && args[0] == Scanner.HelperArgument) { Scanner.RunHelper(); return; }
        if (args.Length > 0 && args[0].StartsWith("chrome-extension://")) // started by the browser
        {
            Shell.BlockChildren();
            Browser.RunMessenger(args[0]);
            return;
        }
        var folder = args.Length > 0 ? Path.GetFullPath(args[0]) : SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero);
        var data = args.Length > 0 ? folder : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Downdraft");
        listPath = Path.Combine(data, "downloads.json");
        settingsPath = Path.Combine(data, "settings.json");

        bool first;
        using (new Mutex(true, "Downdraft-" + listPath.ToLowerInvariant().Replace('\\', '/'), out first))
        {
            if (!first) { ShowOther(); return; }
            if (Scanner.Available().Length > 0) Scanner.StartHelper();
            Shell.BlockChildren();
            Directory.CreateDirectory(data);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
            ServicePointManager.DefaultConnectionLimit = 100;

            settings = Load<Settings>(settingsPath) ?? new Settings();
            if (settings.Folder == null || !Path.IsPathRooted(settings.Folder)) settings.Folder = folder;
            settings.Limit = Math.Max(1, Math.Min(10, settings.Limit));
            Download.SetLimit(settings.Limit);
            settings.Connections = settings.Connections == 0 ? 4 : Math.Max(1, Math.Min(8, settings.Connections));
            Download.Connections = settings.Connections;
            if (settings.Engines == null) settings.Engines = Scanner.Available().Select(e => e.Id).ToArray();
            UseEngines();
            foreach (var d in Load<Download[]>(listPath) ?? new Download[0]) items.Add(d);
            Run();
        }
    }

    // A chosen engine that has since been uninstalled stays chosen, so files fail to scan instead of passing unchecked.
    static void UseEngines()
    {
        Download.Engines = Scanner.Supported.Where(e => settings.Engines.Contains(e.Id)).ToArray();
        Download.AutoScan = !settings.NoScan && Download.Engines.Length > 0;
        if (list != null) UpdateTools();
    }

    static T Find<T>(string name) { return (T)window.FindName(name); }

    static void Run()
    {
        window = (Window)XamlReader.Load(Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"));
        tabs = Find<ListBox>("Tabs");
        var link = Find<TextBox>("Link");
        list = Find<ListBox>("List");

        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(items);
        view.Filter = d => ((Download)d).Tab == CurrentTab;
        view.LiveFilteringProperties.Add("Tab");
        view.IsLiveFiltering = true;
        list.ItemsSource = view;
        list.AddHandler(Button.ClickEvent, new RoutedEventHandler(ItemClick));
        SetUpTools();

        var settingsTab = Find<ListBox>("SettingsTab");
        tabs.SelectionChanged += delegate
        {
            if (tabs.SelectedIndex < 0) return;
            settingsTab.SelectedIndex = -1;
            ShowPage(false);
            view.Refresh();
            Count();
            UpdateTools();
        };
        settingsTab.SelectionChanged += delegate
        {
            if (settingsTab.SelectedIndex < 0) return;
            tabs.SelectedIndex = -1;
            ShowPage(true);
        };
        items.CollectionChanged += delegate { Count(); };
        tabs.SelectedIndex = 0;

        Find<Button>("Add").Click += delegate { Add(link); };
        SetUpSettings();
        SetUpDropAndPaste(link);

        // Windows pushes a maximized window's border off screen.
        window.StateChanged += delegate { Find<Grid>("Root").Margin = new Thickness(window.WindowState == WindowState.Maximized ? 8 : 0); };

        Download.Changed = d => window.Dispatcher.BeginInvoke(new Action(() => { d.NotifyTab(); Count(); UpdateTools(); SaveList(); }));
        Download.Ended = d => window.Dispatcher.BeginInvoke(new Action(() => Notify(d)));
        window.TaskbarItemInfo = new TaskbarItemInfo();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += delegate { ShowTaskbarProgress(); };
        timer.Start();
        Browser.Listen(AddFromBrowser);
        window.SourceInitialized += delegate { Theme.Apply(window); };
        UserPreferenceChangedEventHandler themeChanged = delegate { window.Dispatcher.BeginInvoke(new Action(() => Theme.Apply(window))); };
        SystemEvents.UserPreferenceChanged += themeChanged;
        window.Loaded += delegate { link.Focus(); };
        window.Closing += delegate { foreach (var d in items) d.Pause(); };
        new Application().Run(window);

        SystemEvents.UserPreferenceChanged -= themeChanged;
        if (notice != null) notice.Dispose(); // or its icon would stay behind
        SaveList();
    }

    static string CurrentTab { get { return tabs.SelectedItem == null ? null : (string)((ListBoxItem)tabs.SelectedItem).Tag; } }

    static void ShowPage(bool settingsPage)
    {
        Find<UIElement>("SettingsPage").Visibility = settingsPage ? Visibility.Visible : Visibility.Collapsed;
        Find<UIElement>("DownloadsPage").Visibility = settingsPage ? Visibility.Collapsed : Visibility.Visible;
    }

    static void Count()
    {
        foreach (ListBoxItem tab in tabs.Items)
        {
            int n = items.Count(d => d.Tab == (string)tab.Tag);
            Find<TextBlock>(tab.Tag + "Count").Text = n == 0 ? "" : n.ToString();
            if (tab.IsSelected) Find<UIElement>("Empty").Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    static void Add(TextBox link)
    {
        var links = link.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (links.Length > 0) link.Text = string.Join(" ", AddLinks(links)); // what is left could not be added
        link.Focus();
    }

    /// Starts each link, newest on top. Returns those that failed and shows why.
    static string[] AddLinks(string[] links)
    {
        ShowProblem(null);
        var failed = new List<string>();
        foreach (var link in links)
        {
            try { AddLink(link); }
            catch (Exception e)
            {
                failed.Add(link);
                ShowProblem(e is ArgumentException ? e.Message : Download.Explain(e).Message);
            }
        }
        if (failed.Count < links.Length) tabs.SelectedIndex = 0;
        return failed.ToArray();
    }

    static void AddLink(string link)
    {
        if (items.Count(d => d.Active) >= 200) throw new ArgumentException("There are already 200 downloads waiting.");
        Directory.CreateDirectory(settings.Folder);
        var added = new Download(link, settings.Folder);
        items.Insert(0, added);
        added.Start();
    }

    static string AddFromBrowser(string link)
    {
        try
        {
            window.Dispatcher.Invoke(() => AddLink(link));
            return "";
        }
        catch (ArgumentException e) { return e.Message; }
        catch (Exception e) { return Download.Explain(e).Message; }
    }

    static string[] LinksIn(IDataObject data)
    {
        var text = data.GetData(DataFormats.UnicodeText) as string;
        return text == null ? new string[0] : Regex.Matches(text, @"https?://[^\s""<>]+", RegexOptions.IgnoreCase).Cast<Match>().Select(m => m.Value).Distinct().ToArray();
    }

    static void SetUpDropAndPaste(TextBox link)
    {
        window.AllowDrop = true;
        DragEventHandler over = (s, e) =>
        {
            e.Effects = LinksIn(e.Data).Length > 0 ? e.AllowedEffects & (DragDropEffects.Copy | DragDropEffects.Link) : DragDropEffects.None;
            e.Handled = true;
        };
        window.PreviewDragEnter += over;
        window.PreviewDragOver += over;
        window.PreviewDrop += (s, e) =>
        {
            e.Handled = true;
            var links = LinksIn(e.Data);
            if (links.Length > 0) AddLinks(links);
        };
        // A one-line box keeps only the first line of a paste, so put several links on one line.
        DataObject.AddPastingHandler(link, (s, e) =>
        {
            var links = LinksIn(e.DataObject);
            if (links.Length > 1) e.DataObject = new DataObject(DataFormats.UnicodeText, string.Join(" ", links) + " ");
        });
    }

    static System.Windows.Forms.NotifyIcon notice;

    /// Tells the user about a finished download, unless they are already looking at the window.
    static void Notify(Download d)
    {
        if (window.IsActive || !items.Contains(d)) return;
        if (notice == null)
        {
            notice = new System.Windows.Forms.NotifyIcon { Text = "Downdraft", Icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location) };
            notice.BalloonTipClosed += delegate { notice.Visible = false; };
            EventHandler open = delegate
            {
                notice.Visible = false;
                if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
                window.Activate();
            };
            notice.BalloonTipClicked += open;
            notice.Click += open;
        }
        notice.Visible = true;
        notice.ShowBalloonTip(5000, d.IsDone ? "Download finished" : "Download failed", d.IsDone ? d.Name : d.Name + "\n" + d.Error,
            d.IsDone ? System.Windows.Forms.ToolTipIcon.None : System.Windows.Forms.ToolTipIcon.Warning);
    }

    static void ShowTaskbarProgress()
    {
        var active = items.Where(d => d.Active).ToArray();
        var sized = active.Where(d => d.Total > 0).ToArray();
        var bar = window.TaskbarItemInfo;
        bar.ProgressState = active.Length == 0 ? TaskbarItemProgressState.None : sized.Length == 0 ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
        if (sized.Length > 0) bar.ProgressValue = sized.Sum(d => (double)d.Received) / sized.Sum(d => (double)d.Total);
    }

    static Download[] Selected { get { return list.SelectedItems.Cast<Download>().ToArray(); } }

    static void UpdateTools()
    {
        var chosen = Selected;
        Find<Button>("Resume").IsEnabled = chosen.Any(d => !d.Active && !d.IsDone);
        Find<Button>("Pause").IsEnabled = chosen.Any(d => d.Active);
        Find<Button>("Scan").IsEnabled = chosen.Any(d => d.CanScan) && Download.Engines.Length > 0;
        Find<Button>("Verify").IsEnabled = chosen.Length == 1 && chosen[0].CanScan;
        Find<Button>("Archive").IsEnabled = chosen.Any(d => d.IsDone);
        Find<Button>("Archive").Content = CurrentTab == "Archived" ? "Unarchive" : "Archive";
        Find<Button>("Remove").IsEnabled = chosen.Length > 0;
    }

    static void SetUpTools()
    {
        var hash = Find<TextBox>("Hash");
        list.SelectionChanged += delegate { hash.Visibility = Visibility.Collapsed; UpdateTools(); };
        Find<Button>("Verify").Click += delegate
        {
            hash.Clear();
            hash.Visibility = Visibility.Visible;
            hash.Focus();
        };
        hash.TextChanged += delegate
        {
            var wanted = Download.FindHash(hash.Text);
            if (wanted == null || Selected.Length != 1) return;
            hash.Visibility = Visibility.Collapsed;
            Verify(Selected[0], wanted);
        };
        hash.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) hash.Visibility = Visibility.Collapsed;
            if (e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true; // Enter would press the + button
            ShowProblem("A SHA-256 checksum has 64 characters, using only 0-9 and a-f.");
        };
        Tool("Resume", d => { if (!d.IsDone) d.Start(); });
        Tool("Pause", d => { if (d.Active) d.Pause(); });
        Tool("Archive", d => { if (d.IsDone) d.ToggleArchived(); });
        Tool("Remove", Remove);
        Tool("Scan", Scan);
        list.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Delete) foreach (var d in Selected) Remove(d); };
        UpdateTools();
    }

    static void Tool(string name, Action<Download> act)
    {
        Find<Button>(name).Click += delegate { foreach (var d in Selected) act(d); };
    }

    static async void Verify(Download d, string hash)
    {
        ShowProblem(null);
        try { await d.Verify(hash); }
        catch (Exception x) { ShowProblem(x is FileNotFoundException ? "This file was moved or deleted." : x.Message); }
    }

    static void ShowProblem(string text)
    {
        var problem = Find<TextBlock>("Problem");
        problem.Text = text ?? "";
        problem.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    static async void Remove(Download d)
    {
        try
        {
            await d.Discard();
            items.Remove(d);
            SaveList();
        }
        catch (Exception x) { MessageBox.Show(window, x.Message, "Downdraft"); }
    }

    static async void Scan(Download d)
    {
        if (!d.CanScan) return;
        try
        {
            if (await d.Rescan() == Verdict.Threat && MessageBox.Show(window, d.ScanResult + ":\n" + d.FilePath + "\n\nDelete this file? This cannot be undone.",
                "Downdraft", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                d.DeleteInfected();
        }
        catch (Exception x) { MessageBox.Show(window, x.Message, "Downdraft"); }
    }

    static void SetUpEngines()
    {
        var auto = Find<CheckBox>("AutoScan");
        var panel = Find<StackPanel>("Engines");
        var boxes = Scanner.Supported.Where(e => e.Exe != null || settings.Engines.Contains(e.Id))
            .Select(e => new CheckBox { Content = e.Name, Tag = e.Id, IsChecked = settings.Engines.Contains(e.Id), Margin = new Thickness(0, 10, 0, 0) }).ToArray();
        auto.IsChecked = Download.AutoScan;
        auto.IsEnabled = boxes.Length > 0;
        bool saving = false;
        Action save = () =>
        {
            if (saving) return; // one switch can move another
            saving = true;
            settings.Engines = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToArray();
            if (settings.Engines.Length == 0) auto.IsChecked = false;
            settings.NoScan = auto.IsChecked != true;
            UseEngines();
            Save(settingsPath, settings);
            saving = false;
        };
        // Not Click, which screen readers do not raise.
        foreach (var box in boxes)
        {
            panel.Children.Add(box);
            box.Checked += delegate { save(); };
            box.Unchecked += delegate { save(); };
        }
        auto.Unchecked += delegate { save(); };
        auto.Checked += delegate
        {
            if (boxes.All(b => b.IsChecked != true)) foreach (var b in boxes) b.IsChecked = true;
            save();
        };
        System.Threading.Tasks.Task.Run(() => Scanner.Unsupported()).ContinueWith(t => window.Dispatcher.BeginInvoke(new Action(() =>
        {
            foreach (var name in t.Result) panel.Children.Add(new CheckBox { Content = name + " (installed, but has no scanner this app can use)", IsEnabled = false, Margin = new Thickness(0, 10, 0, 0) });
        })), System.Threading.Tasks.TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    static void Stepper(string fewer, string text, string more, int max, Func<int> get, Action<int> set)
    {
        Action<int> change = by =>
        {
            if (by != 0)
            {
                set(get() + by);
                Save(settingsPath, settings);
            }
            Find<TextBlock>(text).Text = get().ToString();
            Find<Button>(fewer).IsEnabled = get() > 1;
            Find<Button>(more).IsEnabled = get() < max;
        };
        Find<Button>(fewer).Click += delegate { change(-1); };
        Find<Button>(more).Click += delegate { change(1); };
        change(0);
    }

    static void SetUpSettings()
    {
        SetUpEngines();
        Action show = () => Find<TextBlock>("FolderPath").Text = settings.Folder;
        Stepper("Fewer", "LimitText", "More", 10, () => settings.Limit, n => { settings.Limit = n; Download.SetLimit(n); });
        Stepper("FewerParts", "PartsText", "MoreParts", 8, () => settings.Connections, n => settings.Connections = Download.Connections = n);
        var extension = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"extension\manifest.json");
        bool installed = File.Exists(extension);
        Find<UIElement>("ShowExtension").Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        Find<TextBlock>("ExtensionInfo").Text = installed
            ? "In Chrome or Edge, open the extensions page, turn on Developer mode, choose Load unpacked and pick the folder this button shows."
            : "Install Downdraft with DowndraftSetup.exe to use it.";
        Find<Button>("ShowExtension").Click += delegate
        {
            try { Shell.ShowInFolder(Path.GetDirectoryName(extension)); }
            catch (Exception x) { MessageBox.Show(window, x.Message, "Downdraft"); }
        };
        Find<Button>("ChangeFolder").Click += delegate
        {
            var picked = Shell.PickFolder(new WindowInteropHelper(window).Handle);
            if (picked == null) return;
            settings.Folder = picked;
            Save(settingsPath, settings);
            show();
        };
        show();
    }

    static void ItemClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)e.OriginalSource;
        var d = (Download)button.DataContext;
        try
        {
            switch ((string)button.Tag)
            {
                case "Toggle":
                    if (d.Active) d.Pause(); else d.Start();
                    break;
                case "Folder": Shell.ShowInFolder(d.FilePath); break;
            }
        }
        catch (Exception x)
        {
            button.IsEnabled = true;
            MessageBox.Show(window, x.Message, "Downdraft");
        }
    }

    static void ShowOther()
    {
        var me = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName(me.ProcessName).Where(p => p.Id != me.Id && p.MainWindowHandle != IntPtr.Zero))
        {
            ShowWindow(p.MainWindowHandle, 9);
            SetForegroundWindow(p.MainWindowHandle);
        }
    }

    static T Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            using (var f = File.OpenRead(path)) return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(f);
        }
        catch (SerializationException)
        {
            File.Copy(path, path + ".bad", true); // start fresh, but keep the damaged file
            return null;
        }
    }

    static void SaveList() { Save(listPath, items.ToArray()); }

    static void Save<T>(string path, T value)
    {
        try
        {
            using (var f = File.Create(path + ".tmp")) new DataContractJsonSerializer(typeof(T)).WriteObject(f, value);
            if (File.Exists(path)) File.Replace(path + ".tmp", path, null);
            else File.Move(path + ".tmp", path);
        }
        catch (IOException) { } // a full disk must not crash running downloads; the next change saves again
    }

}
