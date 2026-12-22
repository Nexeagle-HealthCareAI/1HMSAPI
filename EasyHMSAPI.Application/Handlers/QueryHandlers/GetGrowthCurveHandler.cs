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
    /// The Admin Dashboard growth curve for one measure and one grouping. Visits and admissions are
    /// counted as on the Growth board (appointments not cancelled; admissions not cancelled and not
    /// pre-admitted); new patients by registration; revenue as money received (payments and
    /// advances, less refunds), in whole rupees. See <see cref="GrowthCurveCalculator"/>.
    /// </summary>
    public class GetGrowthCurveHandler : IRequestHandler<GetGrowthCurveRequestModel, GetGrowthCurveResponseModel>
    {
        public static readonly string[] Measures = { "visits", "patients", "admissions", "revenue" };

        private readonly AppDbContext _context;

        public GetGrowthCurveHandler(AppDbContext context) => _context = context;

        public static GrowthPeriod? ParsePeriod(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "day" => GrowthPeriod.Day,
            "week" => GrowthPeriod.Week,
            "month" => GrowthPeriod.Month,
            "year" => GrowthPeriod.Year,
            _ => null,
        };

        public async Task<GetGrowthCurveResponseModel> Handle(GetGrowthCurveRequestModel request, CancellationToken ct)
        {
            var response = new GetGrowthCurveResponseModel();
            var measure = (request.Measure ?? string.Empty).Trim().ToLowerInvariant();
            var period = ParsePeriod(request.Period);
            if (!Measures.Contains(measure) || period == null)
            {
                response.Message = "Measure must be visits, patients, admissions or revenue, and period day, week, month or year.";
                return response;
            }

            try
            {
                var today = (request.Today ?? AppointmentMoveRules.IstNow(DateTime.UtcNow)).Date;
                var until = today.AddDays(1);
                var hospitalId = request.HospitalId;
                List<DayCount> series;

                switch (measure)
                {
                    case "visits":
                        var visits = await _context.Appointments.AsNoTracking()
                            .Where(a => a.HospitalId == hospitalId && a.ApptDate < until && a.CurrentStatusCode != AppConstants.AppointmentStatus_Cancelled)
                            .Select(a => a.ApptDate).ToListAsync(ct);
                        series = HospitalGrowthCalculator.ZeroFilled(visits, today);
                        break;
                    case "patients":
                        var registered = await _context.PatientRegistrations.AsNoTracking()
                            .Where(p => p.HospitalId == hospitalId && p.RegisteredAt != null && p.RegisteredAt < until)
                            .Select(p => p.RegisteredAt!.Value).ToListAsync(ct);
                        series = HospitalGrowthCalculator.ZeroFilled(registered, today);
                        break;
                    case "admissions":
                        var admitted = await _context.Admission.AsNoTracking()
                            .Where(a => a.HospitalId == hospitalId && a.AdmittedAt < until
                                        && a.StatusCode != IpdConstants.AdmissionStatus.Cancelled && a.StatusCode != IpdConstants.AdmissionStatus.PreAdmit)
                            .Select(a => a.AdmittedAt).ToListAsync(ct);
                        series = HospitalGrowthCalculator.ZeroFilled(admitted, today);
                        break;
                    default:
                        var payments = await _context.BillingPayment.AsNoTracking()
                            .Where(p => p.HospitalId == hospitalId && p.PaidAt < until)
                            .Select(p => new { p.PaidAt, p.Amount, p.PaymentType }).ToListAsync(ct);
                        series = RupeesByDay(payments.Select(p => (p.PaidAt, p.PaymentType == BillingConstants.PaymentType.Refund ? -p.Amount : p.Amount)), today);
                        break;
                }

                var curve = GrowthCurveCalculator.Build(series, today, period.Value);
                response.Data = new GrowthCurveData
                {
                    Measure = measure,
                    Period = period.Value.ToString().ToLowerInvariant(),
                    Unit = measure == "revenue" ? "rupees" : "count",
                    Today = today,
                    HasForecast = curve.HasForecast,
                    Points = curve.Points.Select(p => new GrowthCurvePointModel
                    {
                        Start = p.Start, End = p.End, Actual = p.Actual, Forecast = p.Forecast, Low = p.Low, High = p.High,
                        EarlierForecast = p.EarlierForecast, IsCurrent = p.IsCurrent, SoFar = p.SoFar,
                    }).ToList(),
                    LastCompleteValue = curve.LastCompleteValue,
                    PreviousCompleteValue = curve.PreviousCompleteValue,
                    LastChangePercent = curve.LastChangePercent,
                    RecentChangePercent = curve.RecentChangePercent,
                    RecentPeriods = curve.RecentPeriods,
                    AverageErrorPercent = curve.AverageErrorPercent,
                    BacktestCount = curve.BacktestCount,
                    TrendPercent = curve.TrendPercent,
                    BusiestWeekday = curve.BusiestWeekday?.ToString(),
                    BusiestWeekdayPercent = curve.BusiestWeekdayPercent,
                    QuietestWeekday = curve.QuietestWeekday?.ToString(),
                    QuietestWeekdayPercent = curve.QuietestWeekdayPercent,
                    HighestMonth = curve.HighestMonth,
                    HighestMonthPercent = curve.HighestMonthPercent,
                    LowestMonth = curve.LowestMonth,
                    LowestMonthPercent = curve.LowestMonthPercent,
                    CompletePeriods = curve.CompletePeriods,
                };
                response.Success = true;
                response.Message = curve.HasForecast ? "Growth curve ready." : "Not enough history yet to forecast.";
            }
            catch (Exception ex)
            {
                response.Message = "Could not build the growth curve: " + ex.Message;
            }
            return response;
        }

        /// <summary>Money received per day, zero-filled from the first payment to today, in whole rupees.</summary>
        public static List<DayCount> RupeesByDay(IEnumerable<(DateTime At, decimal Amount)> payments, DateTime today)
        {
            var byDay = payments.GroupBy(p => p.At.Date).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
            if (byDay.Count == 0) return new List<DayCount>();
            var start = byDay.Keys.Min();
            if (start > today) return new List<DayCount>();
            return Enumerable.Range(0, (today - start).Days + 1)
                .Select(i => start.AddDays(i))
                .Select(d => new DayCount(d, byDay.TryGetValue(d, out var v) ? (int)Math.Round(v) : 0))
                .ToList();
        }
    }
}
