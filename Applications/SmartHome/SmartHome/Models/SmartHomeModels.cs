namespace Atomic.SmartHome.Models;

public class DeviceDto
{
    public required string Id { get; set; }
    public string? RelationId { get; set; }
    public required string Name { get; set; }
    public required string DeviceType { get; set; }
    public bool IsReachable { get; set; }
    public bool? IsOn { get; set; }
    public double? CurrentTemperature { get; set; }
    public double? CurrentHumidity { get; set; }
    public string? RoomName { get; set; }
    public List<string> RemoteLinks { get; set; } = [];
}

public class OutletStatusDto
{
    public required string DeviceId { get; set; }
    public required string Name { get; set; }
    public bool IsOn { get; set; }
    public bool IsReachable { get; set; }
}

public class LightStatusDto
{
    public required string DeviceId { get; set; }
    public required string Name { get; set; }
    public bool IsOn { get; set; }
    public int? Brightness { get; set; }
    public int? ColorTemperature { get; set; }
    public double? Hue { get; set; }
    public double? Saturation { get; set; }
    public bool IsReachable { get; set; }
}

public class DimRequest
{
    public int Brightness { get; set; }
}

public class TemperatureRequest
{
    public int Kelvin { get; set; }
}

public class ColorRequest
{
    public int R { get; set; }
    public int G { get; set; }
    public int B { get; set; }
}

public class AnnouncementRequest
{
    public required string Message { get; set; }
    public string? Voice { get; set; }
}

public class VoiceDto
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string Accent { get; set; }
    public required string Gender { get; set; }
}

public class AnnouncementResponse
{
    public required string Id { get; set; }
    public required string Message { get; set; }
}