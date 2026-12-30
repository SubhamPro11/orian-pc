using System.Xml.Linq;
using OrionStore.Services;
using Xunit;

namespace OrionStore.Tests;

public class SettingsAndResourcesTests
{
    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OrionStore.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repo root not found.");
    }

    [Fact]
    public void UserSettingsService_UntrustedImport_RejectsSystemFoldersIgnoresUnknownKeysAndNeverEnablesBackgroundTasks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"orion-uset-sec-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new UserSettingsService(path);
            var safeDefaultDir = svc.Current.InstallLocation;

            var maliciousJson = """
            {
              "SelectedTheme": "Light",
              "InstallLocation": "C:\\Windows\\System32\\evil",
              "AutoUpdateEnabled": true,
              "FirstRunCompleted": true,
              "UnknownScript": "calc.exe",
              "GitHubToken": "ghp_injected"
            }
            """;

            Assert.True(svc.ImportJson(maliciousJson));
            Assert.Equal("Light", svc.Current.SelectedTheme);
            Assert.Equal(safeDefaultDir, svc.Current.InstallLocation);
            Assert.False(svc.Current.AutoUpdateEnabled); // Never auto-enabled from import
            Assert.False(svc.Current.FirstRunCompleted); // Never bypassed from import
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void ValidateInstallLocation_RejectsSystemFoldersAndTraversal()
    {
        Assert.False(UserSettingsService.ValidateInstallLocation(@"C:\Windows\System32").Valid);
        Assert.False(UserSettingsService.ValidateInstallLocation(@"C:\Program Files\Orion").Valid);
        Assert.False(UserSettingsService.ValidateInstallLocation(@"..\relative\path").Valid);
        Assert.False(UserSettingsService.ValidateInstallLocation("").Valid);

        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrionStore", "Apps");
        Assert.True(UserSettingsService.ValidateInstallLocation(local).Valid);
    }

    [Fact]
    public void WindowStateHelper_ClampsSize_AndRecoversOffScreenSavedPosition()
    {
        var monitors = new List<(int X, int Y, int Width, int Height)>
        {
            (0, 0, 1920, 1080)
        };

        var offScreen = WindowStateHelper.NormalizeBounds(99999, 99999, 400, 300, isMaximized: true, monitors);
        Assert.Equal(900, offScreen.Width);
        Assert.Equal(600, offScreen.Height);
        Assert.InRange(offScreen.X, 0, 1920 - 900);
        Assert.InRange(offScreen.Y, 0, 1080 - 600);
        Assert.True(offScreen.IsMaximized);

        var valid = WindowStateHelper.NormalizeBounds(100, 80, 1280, 800, isMaximized: false, monitors);
        Assert.Equal(100, valid.X);
        Assert.Equal(80, valid.Y);
        Assert.Equal(1280, valid.Width);
        Assert.Equal(800, valid.Height);
    }

    [Fact]
    public void FirstRunSkip_MarksCompletedWithoutEnablingBackgroundUpdates()
    {
        var path = Path.Combine(Path.GetTempPath(), $"orion-firstrun-skip-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new UserSettingsService(path);
            var s = svc.Current;
            s.AutoUpdateEnabled = false;
            s.FirstRunCompleted = true; // Simulate clicking Skip
            svc.Save(s);

            var reloaded = new UserSettingsService(path);
            Assert.True(reloaded.Current.FirstRunCompleted);
            Assert.False(reloaded.Current.AutoUpdateEnabled);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void ResourcesResw_ContainsEveryXUidReferencedInXaml()
    {
        var root = ResolveRepoRoot();
        var reswPath = Path.Combine(root, "src", "OrionStore", "Strings", "en-US", "Resources.resw");
        Assert.True(File.Exists(reswPath));

        var doc = XDocument.Load(reswPath);
        var keys = doc.Descendants("data").Select(d => d.Attribute("name")?.Value).Where(k => k != null).ToHashSet();

        Assert.Contains("AppTitle", keys);
        Assert.Contains("FirstRunTitle", keys);

        var xamlFiles = Directory.GetFiles(Path.Combine(root, "src", "OrionStore"), "*.xaml", SearchOption.AllDirectories);
        foreach (var file in xamlFiles)
        {
            var text = File.ReadAllText(file);
            var matches = System.Text.RegularExpressions.Regex.Matches(text, @"x:Uid=""([^""]+)""");
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                var uid = m.Groups[1].Value;
                Assert.True(keys.Any(k => k!.StartsWith(uid + ".", StringComparison.Ordinal)),
                    $"Missing Resources.resw entry for x:Uid='{uid}' in {Path.GetFileName(file)}");
            }
        }
    }
}
