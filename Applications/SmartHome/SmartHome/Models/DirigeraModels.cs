using System.Text.Json.Serialization;

namespace Atomic.SmartHome.Models;

public class DirigeraDevice
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("relationId")]
    public string? RelationId { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("deviceType")]
    public string DeviceType { get; set; } = "";

    [JsonPropertyName("isReachable")]
    public bool IsReachable { get; set; }

    [JsonPropertyName("attributes")]
    public DirigeraDeviceAttributes Attributes { get; set; } = new();

    [JsonPropertyName("capabilities")]
    public DirigeraCapabilities Capabilities { get; set; } = new();

    [JsonPropertyName("room")]
    public DirigeraRoom? Room { get; set; }

    [JsonPropertyName("remoteLinks")]
    public List<string> RemoteLinks { get; set; } = [];
}

public class DirigeraDeviceAttributes
{
    [JsonPropertyName("customName")]
    public string? CustomName { get; set; }

    [JsonPropertyName("isOn")]
    public bool? IsOn { get; set; }

    [JsonPropertyName("lightLevel")]
    public int? LightLevel { get; set; }

    [JsonPropertyName("colorTemperature")]
    public int? ColorTemperature { get; set; }

    [JsonPropertyName("colorHue")]
    public double? ColorHue { get; set; }

    [JsonPropertyName("colorSaturation")]
    public double? ColorSaturation { get; set; }

    [JsonPropertyName("currentTemperature")]
    public double? CurrentTemperature { get; set; }

    [JsonPropertyName("currentRH")]
    public double? CurrentHumidity { get; set; }
}

public class DirigeraCapabilities
{
    [JsonPropertyName("canSend")]
    public List<string> CanSend { get; set; } = [];

    [JsonPropertyName("canReceive")]
    public List<string> CanReceive { get; set; } = [];
}

public class DirigeraRoom
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
}

public class DirigeraPatchOperation
{
    [JsonPropertyName("attributes")]
    public Dictionary<string, object?> Attributes { get; set; } = [];
}

public class DirigeraEvent
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("data")]
    public DirigeraEventData? Data { get; set; }
}

public class DirigeraEventData
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("attributes")]
    public Dictionary<string, object?>? Attributes { get; set; }
}
