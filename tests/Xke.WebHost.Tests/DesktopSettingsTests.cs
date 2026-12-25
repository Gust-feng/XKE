using Xke.Contracts.Requests;
using Xke.Core.Desktop;
using Xke.Storage;
using Xunit;

namespace Xke.WebHost.Tests;

public sealed class DesktopSettingsTests
{
    [Fact]
    public void WindowsDisabledDoesNotEraseThePreferenceOrRewriteTheSystemDecision()
    {
        using var temp = new TemporaryDirectory();
        var root = new XkeDataRoot(temp.RootPath);
        var registrar = new Registrar();
        var service = new DesktopSettingsService(root, registrar);
        var result = service.UpdateSettings(new DesktopSettingsRequest { LaunchAtStartup = true, SilentStartup = true }).Payload;
        Assert.True(result.StartupRegistered);
        Assert.False(result.StartupAllowed);
        Assert.True(service.GetSettings().Payload.Settings.SilentStartup);
        registrar.Fail = true;
        Assert.Throws<InvalidOperationException>(() => service.UpdateSettings(new DesktopSettingsRequest { LaunchAtStartup = false }));
        Assert.True(service.GetSettings().Payload.Settings.LaunchAtStartup);
        Assert.True(service.GetSettings().Payload.Settings.SilentStartup);
        Assert.False(service.UpdateSettings(new DesktopSettingsRequest { CloseToTray = false }).Payload.Settings.CloseToTray);
    }

    [Fact]
    public void UnreadableSettingsAreNeverOverwrittenByAnUnrelatedSave()
    {
        using var temp = new TemporaryDirectory();
        var root = new XkeDataRoot(temp.RootPath);
        Directory.CreateDirectory(root.DesktopDirectory);
        File.WriteAllText(root.DesktopSettingsPath, "damaged");
        var service = new DesktopSettingsService(root, new Registrar());
        Assert.True(root.DesktopSettings().Load().CloseToTray);
        Assert.Throws<InvalidOperationException>(() => service.GetSettings());
        Assert.Throws<InvalidOperationException>(() => service.UpdateSettings(new DesktopSettingsRequest { CloseToTray = false }));
        Assert.Equal("damaged", File.ReadAllText(root.DesktopSettingsPath));
    }

    [Fact]
    public void RollbackDoesNotReplaceUnrelatedStudentFiles()
    {
        using var temp = new TemporaryDirectory();
        var root = new XkeDataRoot(temp.RootPath);
        var student = root.ForStudent("TEST");
        student.SaveProfile(new() { StudentId = "TEST", Name = "before" });
        var unrelated = Path.Combine(student.StudentDirectory, "another-operation.txt");
        Assert.Throws<IOException>(() => student.CommitInitialization<bool>("synthetic", () =>
        {
            student.SaveProfile(new() { StudentId = "TEST", Name = "after" });
            File.WriteAllText(unrelated, "keep");
            throw new IOException("failed login");
        }));
        Assert.Equal("before", student.LoadProfile()!.Name);
        Assert.Equal("keep", File.ReadAllText(unrelated));
    }

    private sealed class Registrar : IDesktopStartupRegistrar
    {
        public bool Fail { get; set; }
        private bool _registered;
        public StartupRegistration GetRegistrationState() => new(_registered, false);
        public void SetRegistrationState(bool enabled)
        {
            if (Fail) throw new InvalidOperationException();
            _registered = enabled;
        }
    }
}
