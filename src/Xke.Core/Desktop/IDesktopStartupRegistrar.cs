namespace Xke.Core.Desktop;

public readonly record struct StartupRegistration(bool? Registered, bool? Allowed = null, bool ManagedElsewhere = false);

public interface IDesktopStartupRegistrar
{
    StartupRegistration GetRegistrationState();

    void SetRegistrationState(bool enabled);
}
