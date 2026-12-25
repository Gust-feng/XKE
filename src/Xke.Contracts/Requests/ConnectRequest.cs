using System.Text.Json.Serialization;

namespace Xke.Contracts.Requests;

public sealed class ConnectRequest
{
    [JsonPropertyName("renew")]
    public bool Renew { get; init; }

    [JsonPropertyName("prelogin_mode")]
    public string PreloginMode { get; init; } = string.Empty;
}
