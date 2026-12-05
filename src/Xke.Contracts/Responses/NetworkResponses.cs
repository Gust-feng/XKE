using System.Text.Json.Serialization;
using Xke.Contracts.Models;

namespace Xke.Contracts.Responses;

public sealed record NetworkProviderCredential(
    [property: JsonPropertyName("account")] string Account,
    [property: JsonPropertyName("password")] string Password);

public sealed record NetworkConfigPayload(
    [property: JsonPropertyName("settings")] NetworkSettingsDocument Settings,
    [property: JsonPropertyName("credentials")] Dictionary<string, NetworkProviderCredential> Credentials,
    [property: JsonPropertyName("campus_account")] string CampusAccount,
    [property: JsonPropertyName("storage_dir")] string StorageDir,
    [property: JsonPropertyName("extension_available")] bool ExtensionAvailable = false,
    [property: JsonPropertyName("extension_enabled")] bool ExtensionEnabled = false,
    [property: JsonPropertyName("extension_profiles")] string ExtensionProfiles = "",
    [property: JsonPropertyName("gateway")] string Gateway = "",
    [property: JsonPropertyName("mac_override")] string MacOverride = "",
    [property: JsonPropertyName("last_ok_profile")] string LastOkProfile = "",
    [property: JsonPropertyName("extension_status")] string ExtensionStatus = "none",
    [property: JsonPropertyName("extension_notice")] string ExtensionNotice = "");

public sealed record NetworkStatusPayload(
    [property: JsonPropertyName("checked_at")] string CheckedAt,
    [property: JsonPropertyName("campus_connected")] bool CampusConnected,
    [property: JsonPropertyName("internet_connected")] bool InternetConnected,
    [property: JsonPropertyName("needs_heartbeat")] bool NeedsHeartbeat,
    [property: JsonPropertyName("portal_host")] string PortalHost,
    [property: JsonPropertyName("portal")] Dictionary<string, object?> Portal,
    [property: JsonPropertyName("interface")] Dictionary<string, object?> Interface,
    [property: JsonPropertyName("external")] Dictionary<string, object?> External,
    [property: JsonPropertyName("settings")] NetworkSettingsDocument Settings,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("provider_label")] string ProviderLabel,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("attempts")] IReadOnlyList<Dictionary<string, object?>> Attempts,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("operation_error")] string OperationError = "",
    [property: JsonPropertyName("extension_available")] bool ExtensionAvailable = false,
    [property: JsonPropertyName("extension_enabled")] bool ExtensionEnabled = false,
    [property: JsonPropertyName("has_extension_profiles")] bool HasExtensionProfiles = false,
    [property: JsonPropertyName("connected_account")] string ConnectedAccount = "",
    [property: JsonPropertyName("mac_display")] string MacDisplay = "",
    [property: JsonPropertyName("disconnect_supported")] bool DisconnectSupported = false);
