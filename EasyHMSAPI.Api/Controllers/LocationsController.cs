using System.Diagnostics.CodeAnalysis;
using EasyHMSAPI.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>Place lookups for address forms. Answers from India Post's pincode directory,
    /// which ships inside the API, so no outside service is called.</summary>
    [ApiController]
    [Route("locations")]
    [Authorize]
    [ExcludeFromCodeCoverage]
    public class LocationsController : ControllerBase
    {
        /// <summary>District, state, post office locality and position of a 6-digit pincode.</summary>
        [HttpGet("pincode/{pincode}")]
        public ActionResult GetPincode(string pincode)
        {
            if (string.IsNullOrWhiteSpace(pincode) || pincode.Trim().Length != 6 || !pincode.Trim().All(char.IsDigit))
                return BadRequest(new { Success = false, Message = "A pincode has 6 digits." });

            var place = PincodeDirectory.Find(pincode);
            if (place == null)
                return Ok(new { Success = false, Message = "This pincode is not in India Post's directory." });

            return Ok(new
            {
                Success = true,
                Message = "Found.",
                Data = new { place.Pincode, place.District, place.State, place.Locality, place.Latitude, place.Longitude, Country = "India" },
            });
        }
    }
}
