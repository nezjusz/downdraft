using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Microsoft.Win32;

/// Installs for the current user only, so it never needs administrator rights.
/// A copy of this program stays in the install folder as the uninstaller.
static class Setup
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Downdraft";
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Downdraft");
    static readonly string Exe = Path.Combine(Folder, "Downdraft.exe");
    static readonly string Uninstaller = Path.Combine(Folder, "uninstall.exe");
    static readonly string StartLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Downdraft.lnk");
    static readonly string DesktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Downdraft.lnk");
    static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Downdraft");

    static readonly string[] ExtensionFiles = { "manifest.json", "background.js", "popup.html", "popup.js", "icon.png" };
    static readonly string Extension = Path.Combine(Folder, "extension");
    static readonly string Messenger = Path.Combine(Folder, "messenger.json");
    static readonly string[] BrowserKeys = { @"Software\Google\Chrome\NativeMessagingHosts\" + Browser.HostName, @"Software\Microsoft\Edge\NativeMessagingHosts\" + Browser.HostName };

    [STAThread]
    static int Main(string[] args)
    {
        Shell.Harden();
        bool uninstall = args.Contains("--uninstall");
        if (args.Contains("--quiet"))
        {
            try { if (uninstall) Uninstall(false); else Install(File.Exists(DesktopLink)); return 0; }
            catch (Exception) { return 1; }
        }
        ShowWindow(uninstall);
        return 0;
    }

    static Stream Resource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }

    static void ShowWindow(bool uninstall)
    {
        var app = new Application();
        app.Resources = ((Window)XamlReader.Load(Resource("MainWindow.xaml"))).Resources; // the app's own styles
        app.ShutdownMode = ShutdownMode.OnMainWindowClose;
        var window = (Window)XamlReader.Load(Resource("Setup.xaml"));
        app.MainWindow = window;
        var heading = (TextBlock)window.FindName("Heading");
        var info = (TextBlock)window.FindName("Info");
        var option = (CheckBox)window.FindName("Option");
        var go = (Button)window.FindName("Go");

        bool update = File.Exists(Exe), done = false, busy = false;
        heading.Text = uninstall ? "Uninstall Downdraft" : update ? "Update Downdraft" : "Install Downdraft";
        info.Text = uninstall ? "Your downloaded files stay where they are." : "Installs just for you, with no administrator rights needed.";
        if (update) info.Text += " If Downdraft is open, it will close. Unfinished downloads are paused.";
        option.Content = uninstall ? "Also delete my download list and settings" : "Add a desktop shortcut";
        option.IsChecked = !uninstall && File.Exists(DesktopLink);
        go.Content = uninstall ? "Uninstall" : update ? "Update" : "Install";

        go.Click += async delegate
        {
            if (done)
            {
                if (!uninstall) Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false });
                window.Close();
                return;
            }
            bool chosen = option.IsChecked == true;
            busy = true;
            go.IsEnabled = option.IsEnabled = false;
            try
            {
                await Task.Run(() => { if (uninstall) Uninstall(chosen); else Install(chosen); });
                done = true;
                heading.Text = uninstall ? "Downdraft is uninstalled" : "Downdraft is ready";
                info.Text = uninstall ? "Your downloaded files are still there." : "You can find it in the Start menu.";
                go.Content = uninstall ? "Close" : "Open Downdraft";
                option.Visibility = Visibility.Collapsed;
            }
            catch (Exception e)
            {
                info.Text = e.Message;
                option.IsEnabled = true;
            }
            busy = false;
            go.IsEnabled = true;
            go.Focus();
        };
        window.Closing += (s, e) => e.Cancel = busy;
        window.SourceInitialized += delegate { Theme.Apply(window); };
        app.Run(window);
    }

    static void Install(bool desktop)
    {
        CloseApp();
        Directory.CreateDirectory(Folder);
        Extract("Downdraft.exe", Exe);
        Directory.CreateDirectory(Extension);
        foreach (var name in ExtensionFiles) Extract(name, Path.Combine(Extension, name));
        // Tells Chrome and Edge which program to start, and that only our extension may use it.
        File.WriteAllText(Messenger, "{\"name\":\"" + Browser.HostName + "\",\"description\":\"Downdraft\",\"path\":\"Downdraft.exe\",\"type\":\"stdio\",\"allowed_origins\":[\"" + Browser.Origin + "\"]}");
        foreach (var name in BrowserKeys)
            using (var key = Registry.CurrentUser.CreateSubKey(name)) key.SetValue("", Messenger);
        var me = Assembly.GetExecutingAssembly().Location;
        if (!string.Equals(me, Uninstaller, StringComparison.OrdinalIgnoreCase))
            using (var source = File.OpenRead(me)) // copies the contents only, without the "from the internet" mark
            using (var target = File.Create(Uninstaller)) source.CopyTo(target);

        Link(StartLink);
        if (desktop) Link(DesktopLink); else File.Delete(DesktopLink);
        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", "Downdraft");
            key.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
            key.SetValue("Publisher", "nezjusz");
            key.SetValue("DisplayIcon", Exe);
            key.SetValue("InstallLocation", Folder);
            key.SetValue("UninstallString", "\"" + Uninstaller + "\" --uninstall");
            key.SetValue("QuietUninstallString", "\"" + Uninstaller + "\" --uninstall --quiet");
            key.SetValue("EstimatedSize", (int)((new FileInfo(Exe).Length + new FileInfo(Uninstaller).Length) / 1024));
            key.SetValue("NoModify", 1);
            key.SetValue("NoRepair", 1);
        }
    }

    static void Extract(string resource, string path)
    {
        using (var source = Resource(resource))
        using (var target = File.Create(path)) source.CopyTo(target);
    }

    static void Uninstall(bool deleteData)
    {
        CloseApp();
        File.Delete(Exe);
        foreach (var name in BrowserKeys) Registry.CurrentUser.DeleteSubKeyTree(name, false);
        File.Delete(Messenger);
        if (Directory.Exists(Extension))
        {
            foreach (var name in ExtensionFiles) File.Delete(Path.Combine(Extension, name));
            DeleteIfEmpty(Extension);
        }
        File.Delete(StartLink);
        File.Delete(DesktopLink);
        if (deleteData && Directory.Exists(Data)) Directory.Delete(Data, true);
        // A running program cannot delete itself but can be moved, so it goes to the temp folder, which Windows cleans up.
        if (File.Exists(Uninstaller)) File.Move(Uninstaller, Path.Combine(Path.GetTempPath(), "downdraft-uninstall-" + Guid.NewGuid() + ".exe"));
        DeleteIfEmpty(Folder);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
    }

    // Anything else in there was not put there by us.
    static void DeleteIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    static void CloseApp()
    {
        var running = Process.GetProcessesByName("Downdraft").Where(IsInstalledCopy).ToArray();
        foreach (var p in running) p.CloseMainWindow();
        if (running.Any(p => !p.WaitForExit(10000))) throw new IOException("Downdraft is still open. Close it and try again.");
    }

    static bool IsInstalledCopy(Process p)
    {
        try { return string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; } // already closed, or another user's
    }

    static void Link(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = Exe;
        link.WorkingDirectory = Folder;
        link.Description = "Download manager";
        link.Save();
    }
}
