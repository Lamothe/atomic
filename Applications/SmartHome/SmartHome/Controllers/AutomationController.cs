using Atomic.SmartHome.Services.Implementation;
using Microsoft.AspNetCore.Mvc;

namespace Atomic.SmartHome.Controllers;

[ApiController]
[Route("api/automations")]
public class AutomationController(AutomationStore store, AutomationEngine engine) : ControllerBase
{
    [HttpGet] public IActionResult Get() => Ok(new { rules = store.Read(), status = engine.Status() });
    [HttpPut] public IActionResult Put([FromBody] AutomationRule[] rules)
    {
        try { store.Save(rules); return NoContent(); }
        catch (ArgumentException e) { return BadRequest(new { error = e.Message }); }
    }
}
