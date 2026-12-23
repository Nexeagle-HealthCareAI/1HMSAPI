using System.Text.Json.Nodes;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>
    /// Block outlines around the hospital for the catchment map: every block any part of which lies
    /// within 200 km, whether or not it sent patients, so blocks with none show too. Outlines only:
    /// the counts come from the catchment answer and are joined on the block code in the browser.
    /// </summary>
    public class GetCatchmentShapesHandler : IRequestHandler<GetCatchmentShapesRequestModel, GetCatchmentShapesResponseModel>
    {
        public const decimal ReachKm = 200m;
        private readonly AppDbContext _context;

        public GetCatchmentShapesHandler(AppDbContext context) => _context = context;

        public async Task<GetCatchmentShapesResponseModel> Handle(GetCatchmentShapesRequestModel request, CancellationToken ct)
        {
            var response = new GetCatchmentShapesResponseModel { Attribution = BlockShapeDirectory.Attribution };
            var hospital = await _context.Hospitals.AsNoTracking()
                .Where(h => h.HospitalID == request.HospitalId)
                .Select(h => new { h.Latitude, h.Longitude })
                .FirstOrDefaultAsync(ct);
            if (hospital == null)
            {
                response.Message = "Hospital not found.";
                return response;
            }
            if (hospital.Latitude == null || hospital.Longitude == null)
            {
                response.Success = true;
                response.Message = "Set the hospital's location to see the map.";
                return response;
            }

            var features = new JsonArray();
            foreach (var s in BlockShapeDirectory.Within(hospital.Latitude.Value, hospital.Longitude.Value, ReachKm).OrderBy(s => s.Code))
            {
                features.Add(new JsonObject
                {
                    ["type"] = "Feature",
                    ["id"] = s.Code,
                    ["properties"] = new JsonObject
                    {
                        ["code"] = s.Code, ["name"] = s.Name, ["district"] = s.District, ["state"] = s.State,
                        ["lat"] = s.Latitude, ["lng"] = s.Longitude,
                        ["nearestKm"] = BlockShapeDirectory.NearestKm(s, hospital.Latitude.Value, hospital.Longitude.Value),
                    },
                    ["geometry"] = s.Geometry.DeepClone(),
                });
            }
            response.Shapes = new JsonObject { ["type"] = "FeatureCollection", ["features"] = features };
            response.Success = true;
            response.Message = features.Count == 0 ? "No block outlines are loaded for this area yet." : $"{features.Count} block outlines.";
            return response;
        }
    }
}
