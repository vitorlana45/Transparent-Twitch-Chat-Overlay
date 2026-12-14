using System.Text.Json.Serialization;

namespace TransparentTwitchChatWPF.Platforms;

/// <summary>
/// A chat message from a non-Twitch platform (Kick, TikTok), forwarded to the
/// NativeChat overlay as a "platformMessage" web message.
/// </summary>
public sealed class PlatformChatMessage
{
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "chat"; // chat | gift | delete
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("userId")] public string UserId { get; set; } = "";
    [JsonPropertyName("color")] public string Color { get; set; } = "";
    [JsonPropertyName("isMod")] public bool IsMod { get; set; }
    [JsonPropertyName("runs")] public List<object> Runs { get; set; } = new();

    public static object TextRun(string text) => new { text };

    public static object ImageRun(string url) => new { emoji = new { image = new[] { new { url } } } };
}

/// <summary>Connection state of a platform, shown in the overlay and logs.</summary>
public sealed class PlatformStats
{
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("viewers")] public string Viewers { get; set; } = "";
    [JsonPropertyName("likes")] public string Likes { get; set; } = "";
}

public sealed class PlatformStatus
{
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = ""; // connecting | connected | disconnected | error
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
    [JsonPropertyName("notify")] public bool Notify { get; set; }
}
