using Microsoft.AspNetCore.Mvc;
using PottaAPI.Models;
using PottaAPI.Services.Interfaces;
using System;
using System.Threading.Tasks;

namespace PottaAPI.Controllers
{
    /// <summary>
    /// Read-only POS preferences from the desktop Profile table.
    /// Desktop owns writes; mobile clients consume these to align UX.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    [Produces("application/json")]
    public class SettingsController : ControllerBase
    {
        private readonly IPosSettingsService _posSettingsService;

        public SettingsController(IPosSettingsService posSettingsService)
        {
            _posSettingsService = posSettingsService;
        }

        /// <summary>Get POS preferences (table service, selection mode, seat selection).</summary>
        /// <remarks>
        /// Use <c>enableSeatSelection</c> to decide whether to show seat pickers.
        /// Use <c>tableSelectionMode</c> (<c>floorplan</c> | <c>dialog</c>) for table picker UX.
        /// Use <c>operationMode</c> / <c>isTableServiceMode</c> to show or hide table flows.
        /// </remarks>
        /// <response code="200">POS settings</response>
        /// <response code="500">Database error</response>
        [HttpGet("pos")]
        [ProducesResponseType(typeof(PosSettingsDto), 200)]
        [ProducesResponseType(500)]
        public async Task<ActionResult<PosSettingsDto>> GetPosSettings()
        {
            try
            {
                var settings = await _posSettingsService.GetPosSettingsAsync();
                return Ok(settings);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error retrieving POS settings", error = ex.Message });
            }
        }
    }
}
