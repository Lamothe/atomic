using System.Text.Json.Serialization;

namespace Atomic.SmartHome.Models;

public class DirigeraOptions
{
    public const string Dirigera = nameof(Dirigera);

    public required string Ip { get; set; }
    public string StorePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config", "atomic", "dirigera-token.json");
}

public class DirigeraTokenResponse
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = "";
}

public class CastOptions
{
    public const string Cast = nameof(Cast);

    public required string SpeakerName { get; set; }
    public string SpeakerIp { get; set; } = "";
    public string AnnouncementUrlBase { get; set; } = "";
    public string VoiceName { get; set; } = "af_heart";
}
