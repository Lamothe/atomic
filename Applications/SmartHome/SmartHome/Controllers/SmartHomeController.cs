using Atomic.SmartHome.Models;
using Atomic.SmartHome.Services;
using Microsoft.AspNetCore.Mvc;

namespace Atomic.SmartHome.Controllers;

[ApiController]
[Route("api/smart-home")]
public class SmartHomeController(
    ISmartHomeService smartHome,
    IDirigeraHub hub,
    ICastService cast,
    ILogger<SmartHomeController> logger) : ControllerBase
{
    [HttpGet("hub-status")]
    public IActionResult GetHubStatus()
    {
        return Ok(new ApiResponse<object>
        {
            Data = new { isPaired = hub.IsPaired },
            Success = true,
        });
    }

    [HttpPost("pair")]
    public async Task<IActionResult> StartPairing(CancellationToken ct)
    {
        try
        {
            var code = await hub.StartPairingAsync(ct);
            return Ok(new ApiResponse<object>
            {
                Data = new { code, message = "Press the action button on your Dirigera hub within 60 seconds" },
                Success = true,
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start pairing");
            return StatusCode(500, new ApiResponse<object>
            {
                Data = new { message = "Failed to connect to Dirigera hub. Is it online?" },
                Success = false,
            });
        }
    }

    [HttpPost("pair/confirm")]
    public async Task<IActionResult> ConfirmPairing(CancellationToken ct)
    {
        var success = await hub.CompletePairingAsync(ct);
        return Ok(new ApiResponse<object>
        {
            Data = new { success, message = success ? "Pairing complete" : "Waiting for button press..." },
            Success = true,
        });
    }

    [HttpGet("devices")]
    public async Task<IActionResult> GetDevices(CancellationToken ct)
    {
        if (!hub.IsPaired)
            return Ok(new ApiResponse<IReadOnlyList<DeviceDto>>
            {
                Data = [],
                Success = true,
            });
        var devices = await smartHome.GetDevicesAsync(ct);
        return Ok(new ApiResponse<IReadOnlyList<DeviceDto>> { Data = devices, Success = true });
    }

    [HttpGet("devices/{id}")]
    public async Task<IActionResult> GetDevice(string id, CancellationToken ct)
    {
        var status = await smartHome.GetLightStatusAsync(id, ct);
        return Ok(new ApiResponse<LightStatusDto> { Data = status, Success = true });
    }

    [HttpPost("lights/{id}/on")]
    public async Task<IActionResult> TurnOn(string id, [FromQuery] int? brightness, CancellationToken ct)
    {
        var status = await smartHome.TurnOnAsync(id, brightness, ct);
        return Ok(new ApiResponse<LightStatusDto> { Data = status, Success = true });
    }

    [HttpPost("lights/{id}/off")]
    public async Task<IActionResult> TurnOff(string id, CancellationToken ct)
    {
        var status = await smartHome.TurnOffAsync(id, ct);
        return Ok(new ApiResponse<LightStatusDto> { Data = status, Success = true });
    }

    [HttpPost("lights/{id}/toggle")]
    public async Task<IActionResult> Toggle(string id, CancellationToken ct)
    {
        var status = await smartHome.ToggleAsync(id, ct);
        return Ok(new ApiResponse<LightStatusDto> { Data = status, Success = true });
    }

    [HttpPost("lights/{id}/dim")]
    public async Task<IActionResult> Dim(string id, [FromBody] DimRequest req, CancellationToken ct)
    {
        var status = await smartHome.DimAsync(id, req.Brightness, ct);
        return Ok(new ApiResponse<LightStatusDto> { Data = status, Success = true });
    }

    [HttpPost("lights/{id}/temperature")]
    public async Task<IActionResult> SetTemperature(string id, [FromBody] TemperatureRequest req, CancellationToken ct)
    {
        var status = await smartHome.SetColorTemperatureAsync(id, req.Kelvin, ct);
        return Ok(new ApiResponse<LightStatusDto> { Data = status, Success = true });
    }

    [HttpPost("lights/{id}/color")]
    public async Task<IActionResult> SetColor(string id, [FromBody] ColorRequest req, CancellationToken ct)
    {
        var status = await smartHome.SetColorAsync(id, req.R, req.G, req.B, ct);
        return Ok(new ApiResponse<LightStatusDto> { Data = status, Success = true });
    }

    [HttpPost("outlets/{id}/toggle")]
    public async Task<IActionResult> ToggleOutlet(string id, CancellationToken ct)
    {
        var status = await smartHome.ToggleOutletAsync(id, ct);
        return Ok(new ApiResponse<OutletStatusDto> { Data = status, Success = true });
    }

    [HttpGet("voices")]
    public IActionResult GetVoices()
    {
        var voices = cast.GetVoices();
        return Ok(new ApiResponse<IReadOnlyList<VoiceDto>> { Data = voices, Success = true });
    }

    [HttpPost("announce")]
    public async Task<IActionResult> Announce([FromBody] AnnouncementRequest req, CancellationToken ct)
    {
        logger.LogInformation("Announcement: {Message} (voice: {Voice})", req.Message, req.Voice ?? "default");
        var id = await cast.AnnounceAsync(req.Message, req.Voice, ct);
        return Ok(new ApiResponse<AnnouncementResponse>
        {
            Data = new AnnouncementResponse { Id = id, Message = req.Message },
            Success = true,
        });
    }

    [HttpGet("announcement/{id}")]
    public IActionResult GetAnnouncement(string id)
    {
        var data = cast.GetAnnouncement(id);
        if (data == null) return NotFound();

        return File(data, "audio/wav");
    }

}
