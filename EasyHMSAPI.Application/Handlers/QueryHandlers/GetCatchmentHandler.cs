using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>
    /// The Admin Dashboard catchment map: patients, visits and admissions by block and by pincode,
    /// with their distance from the hospital, for a period and the same length before it. Visits
    /// and admissions are counted as on the Growth board. See <see cref="CatchmentCalculator"/>.
    /// Counts only: no names, phone numbers or addresses leave this handler.
    /// </summary>
    public class GetCatchmentHandler : IRequestHandler<GetCatchmentRequestModel, GetCatchmentResponseModel>
    {
        public const int MaxDays = 731;
        private readonly AppDbContext _context;

        public GetCatchmentHandler(AppDbContext context) => _context = context;

        public async Task<GetCatchmentResponseModel> Handle(GetCatchmentRequestModel request, CancellationToken ct)
        {
            var response = new GetCatchmentResponseModel();
            var to = (request.To ?? AppointmentMoveRules.IstNow(DateTime.UtcNow)).Date;
            var from = (request.From ?? to.AddDays(-89)).Date;
            if (from > to || (to - from).Days + 1 > MaxDays)
            {
                response.Message = "Choose a period of one day to two years, with the start before the end.";
                return response;
            }

            try
            {
                var hospital = await _context.Hospitals.AsNoTracking()
                    .Where(h => h.HospitalID == request.HospitalId)
                    .Select(h => new { h.Name, h.Latitude, h.Longitude })
                    .FirstOrDefaultAsync(ct);
                if (hospital == null)
                {
                    response.Message = "Hospital not found.";
                    return response;
                }

                var data = new CatchmentData
                {
                    From = from, To = to, HospitalName = hospital.Name ?? string.Empty,
                    HospitalLatitude = hospital.Latitude, HospitalLongitude = hospital.Longitude,
                    BandEdgesKm = CatchmentCalculator.BandEdgesKm,
                };
                response.Data = data;
                if (hospital.Latitude == null || hospital.Longitude == null)
                {
                    response.Success = true;
                    response.Message = "Set the hospital's location to see the map.";
                    return response;
                }

                var days = (to - from).Days + 1;
                var since = from.AddDays(-days);
                var until = to.AddDays(1);
                var hospitalId = request.HospitalId;

                var visits = await _context.Appointments.AsNoTracking()
                    .Where(a => a.HospitalId == hospitalId && a.ApptDate >= since && a.ApptDate < until
                                && a.CurrentStatusCode != AppConstants.AppointmentStatus_Cancelled && a.PatientId != null)
                    .Select(a => new { a.PatientId, a.ApptDate })
                    .ToListAsync(ct);
                var admissions = await _context.Admission.AsNoTracking()
                    .Where(a => a.HospitalId == hospitalId && a.AdmittedAt >= since && a.AdmittedAt < until
                                && a.StatusCode != IpdConstants.AdmissionStatus.Cancelled && a.StatusCode != IpdConstants.AdmissionStatus.PreAdmit)
                    .Select(a => new { a.PatientId, a.AdmittedAt })
                    .ToListAsync(ct);
                var registered = await _context.PatientRegistrations.AsNoTracking()
                    .Where(p => p.HospitalId == hospitalId && p.PatientId != null)
                    .Select(p => new CatchmentPatient(p.PatientId!, p.Sex, p.Pincode, p.Block, p.District, p.State))
                    .ToListAsync(ct);

                var events = visits.Select(v => new CatchmentEvent(v.PatientId!, v.ApptDate, false))
                    .Concat(admissions.Where(a => a.PatientId != null).Select(a => new CatchmentEvent(a.PatientId, a.AdmittedAt, true)))
                    .ToList();
                var result = CatchmentCalculator.Build(hospital.Latitude.Value, hospital.Longitude.Value, registered, events, from, to);

                CatchmentCountsModel Counts(SexCounts c) => new()
                {
                    Patients = c.Patients, Visits = c.Visits, Admissions = c.Admissions,
                    PrevPatients = c.PrevPatients, PrevVisits = c.PrevVisits, PrevAdmissions = c.PrevAdmissions,
                };
                CatchmentAreaModel Area(CatchmentArea a, bool isPlace) => new()
                {
                    Key = a.Key, Name = a.Name, Block = a.Block, District = a.District, State = a.State, Pincode = a.Pincode,
                    BlockKey = isPlace ? a.Key[..a.Key.LastIndexOf('|')] : a.Key,
                    BlockCode = a.BlockCode, NearestKm = a.NearestKm, HasShape = a.HasShape,
                    Latitude = a.Latitude, Longitude = a.Longitude, DistanceKm = a.DistanceKm, PlacedBy = a.PlacedBy, Counts = Counts(a.Counts),
                };
                data.Blocks = result.Blocks.Select(b => Area(b, false)).ToList();
                data.Places = result.Places.Select(p => Area(p, true)).ToList();
                data.Unplaced = Counts(result.Unplaced);
                data.SeriesUnit = result.SeriesUnit;
                data.HasBlockShapes = BlockShapeDirectory.Count > 0;
                data.Series = result.Series.Select(b => new CatchmentBucketModel { Start = b.Start, Bands = b.Bands, Sexes = b.Sexes }).ToList();
                response.Success = true;
                response.Message = "Catchment ready.";
            }
            catch (Exception ex)
            {
                response.Message = "Could not build the catchment map: " + ex.Message;
            }
            return response;
        }
    }
}
