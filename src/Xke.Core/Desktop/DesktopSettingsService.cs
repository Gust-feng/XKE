using Xke.Contracts.Models;
using Xke.Contracts.Requests;
using Xke.Contracts.Responses;
using Xke.Storage;

namespace Xke.Core.Desktop;

public sealed class DesktopSettingsService
{
    private readonly XkeDataRoot _dataRoot;
    private readonly IDesktopStartupRegistrar _startupRegistrar;

    public DesktopSettingsService(XkeDataRoot dataRoot, IDesktopStartupRegistrar startupRegistrar)
    {
        _dataRoot = dataRoot;
        _startupRegistrar = startupRegistrar;
    }

    private readonly object _gate = new();

    public (string Message, DesktopSettingsPayload Payload) GetSettings()
    {
        lock (_gate)
        {
            var settings = _dataRoot.DesktopSettings().Load(allowFallback: false);
            return ("桌面设置已加载", Describe(settings));
        }
    }

    private DesktopSettingsPayload Describe(DesktopSettingsDocument settings)
    {
        var state = _startupRegistrar.GetRegistrationState();
        return new(settings, state.Registered, state.Allowed, state.ManagedElsewhere);
    }

    public (string Message, DesktopSettingsPayload Payload) UpdateSettings(DesktopSettingsRequest request)
    {
        lock (_gate)
        {
            var store = _dataRoot.DesktopSettings();
            var current = store.Load(allowFallback: false);
            var next = XkeDesktopSettingsStore.Normalize(new DesktopSettingsDocument
            {
                AutoUpdateEnabled = request.AutoUpdateEnabled ?? current.AutoUpdateEnabled,
                LaunchAtStartup = request.LaunchAtStartup ?? current.LaunchAtStartup,
                SilentStartup = request.SilentStartup ?? current.SilentStartup,
                CloseToTray = request.CloseToTray ?? current.CloseToTray,
            });

            var before = Describe(next);
            if (request.LaunchAtStartup is not bool enabled || before.StartupRegistered == enabled)
            {
                store.Save(next);
                return ("桌面设置已保存", before);
            }
            if (before.StartupManagedElsewhere)
                throw new InvalidOperationException("请在已注册的 XKE 版本中修改开机启动。");

            // The Windows approval decision is independent of the Run command and stays user controlled.
            store.Save(next);
            try
            {
                _startupRegistrar.SetRegistrationState(enabled);
                var after = Describe(next);
                if (after.StartupRegistered != enabled)
                    throw new InvalidOperationException("开机启动项未能更新，请检查 Windows 启动应用。");
                return ("桌面设置已保存", after);
            }
            catch
            {
                store.Save(current);
                throw;
            }
        }
    }
}
