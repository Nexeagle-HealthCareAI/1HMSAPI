using Microsoft.AspNetCore.Http;
using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading.Tasks;

namespace EasyHMSAPI.Api.Controllers.V1
{
    [Route("api/v1/[controller]")]
    [ApiController]
    [Authorize]
    [ServiceFilter(typeof(HospitalAccessFilter))]
    public class HrController : ControllerBase
    {
        private readonly IMediator _mediator;

        public HrController(IMediator mediator)
        {
            _mediator = mediator;
        }

        // ─── Employees ────────────────────────────────────────────────────────
        [HttpPost("employees")]
        [RequiresPermission("hr.manage_employees")]
        public async Task<ActionResult<CreateHrEmployeeResponseModel>> CreateEmployee(
            [FromBody] CreateHrEmployeeRequestModel request)
        {
            // UserId here means "who performed this creation" (audit trail), not the new
            // employee's own login -- always the caller's identity, never client-supplied.
            request.UserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            if (result.Success)
            {
                return Ok(result);
            }
            return BadRequest(result);
        }

        [HttpGet("employees")]
        [RequiresPermission("hr.view_dashboard", "hr.manage_employees")]
        public async Task<ActionResult<GetHrEmployeesResponseModel>> GetEmployees(
            [FromQuery] Guid hospitalId,
            [FromQuery] string? dept = null,
            [FromQuery] string? type = null,
            [FromQuery] int page = 1,
            [FromQuery] int take = 20)
        {
            var request = new GetHrEmployeesRequestModel
            {
                HospitalId = hospitalId,
                DepartmentId = dept,
                EmploymentType = type,
                PageNumber = page,
                PageSize = take,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        [HttpGet("employees/{hrEmployeeId:guid}")]
        [RequiresPermission("hr.manage_employees", "hr.view_dashboard")]
        public async Task<ActionResult<GetHrEmployeeDetailResponseModel>> GetEmployee(Guid hrEmployeeId, [FromQuery] Guid hospitalId)
        {
            var result = await _mediator.Send(new GetHrEmployeeDetailRequestModel
            {
                HospitalId = hospitalId,
                HrEmployeeId = hrEmployeeId,
                CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            });
            if (result.Forbidden) return StatusCode(403, result);
            if (result.NotFound) return NotFound(result);
            return Ok(result);
        }

        [HttpPut("employees/{hrEmployeeId:guid}")]
        [RequiresPermission("hr.manage_employees")]
        public Task<ActionResult<HrStaffRecordResponseModel>> UpdateEmployee(Guid hrEmployeeId, [FromBody] UpdateHrEmployeeRequestModel request)
            => SendStaffRecord(hrEmployeeId, request);

        [HttpPut("employees/{hrEmployeeId:guid}/salary-structure")]
        [RequiresPermission("hr.manage_payroll")]
        public Task<ActionResult<HrStaffRecordResponseModel>> SetSalaryStructure(Guid hrEmployeeId, [FromBody] SetHrSalaryStructureRequestModel request)
            => SendStaffRecord(hrEmployeeId, request);

        [HttpPost("employees/{hrEmployeeId:guid}/credentials")]
        [RequiresPermission("hr.manage_employees")]
        public Task<ActionResult<HrStaffRecordResponseModel>> AddCredential(Guid hrEmployeeId, [FromBody] SaveHrCredentialRequestModel request)
        {
            request.HrEmployeeCredentialId = null;
            return SendStaffRecord(hrEmployeeId, request);
        }

        [HttpPut("employees/{hrEmployeeId:guid}/credentials/{credentialId:guid}")]
        [RequiresPermission("hr.manage_employees")]
        public Task<ActionResult<HrStaffRecordResponseModel>> UpdateCredential(Guid hrEmployeeId, Guid credentialId, [FromBody] SaveHrCredentialRequestModel request)
        {
            request.HrEmployeeCredentialId = credentialId;
            return SendStaffRecord(hrEmployeeId, request);
        }

        [HttpPost("employees/{hrEmployeeId:guid}/vaccinations")]
        [RequiresPermission("hr.manage_employees")]
        public Task<ActionResult<HrStaffRecordResponseModel>> AddVaccination(Guid hrEmployeeId, [FromBody] AddHrVaccinationRequestModel request)
            => SendStaffRecord(hrEmployeeId, request);

        [HttpPost("employees/{hrEmployeeId:guid}/needle-sticks")]
        [RequiresPermission("hr.manage_employees")]
        public Task<ActionResult<HrStaffRecordResponseModel>> AddNeedleStick(Guid hrEmployeeId, [FromBody] AddHrNeedleStickRequestModel request)
            => SendStaffRecord(hrEmployeeId, request);

        /// <summary>Set or replace the staff photo (multipart: file). JPEG, PNG or WebP up to 5 MB.</summary>
        [HttpPost("employees/{hrEmployeeId:guid}/photo")]
        [RequiresPermission("hr.manage_employees")]
        [RequestSizeLimit(6_000_000)]
        public Task<ActionResult<HrStaffRecordResponseModel>> UploadPhoto(Guid hrEmployeeId, [FromQuery] Guid hospitalId, IFormFile? file)
            => SendStaffRecord(hrEmployeeId, new UploadHrEmployeePhotoRequestModel { HospitalId = hospitalId, File = file });

        [HttpDelete("employees/{hrEmployeeId:guid}/photo")]
        [RequiresPermission("hr.manage_employees")]
        public Task<ActionResult<HrStaffRecordResponseModel>> RemovePhoto(Guid hrEmployeeId, [FromQuery] Guid hospitalId)
            => SendStaffRecord(hrEmployeeId, new RemoveHrEmployeePhotoRequestModel { HospitalId = hospitalId });

        /// <summary>Keep a document on the staff record (multipart: file, documentType, title). PDF or picture up to 10 MB.</summary>
        [HttpPost("employees/{hrEmployeeId:guid}/documents")]
        [RequiresPermission("hr.manage_employees")]
        [RequestSizeLimit(11_000_000)]
        public Task<ActionResult<HrStaffRecordResponseModel>> AddDocument(Guid hrEmployeeId, [FromQuery] Guid hospitalId, IFormFile? file,
            [FromForm] string? documentType, [FromForm] string? title)
            => SendStaffRecord(hrEmployeeId, new AddHrEmployeeDocumentRequestModel
            {
                HospitalId = hospitalId, File = file, DocumentType = documentType ?? "OTHER", Title = title
            });

        [HttpDelete("employees/{hrEmployeeId:guid}/documents/{documentId:guid}")]
        [RequiresPermission("hr.manage_employees")]
        public Task<ActionResult<HrStaffRecordResponseModel>> RemoveDocument(Guid hrEmployeeId, Guid documentId, [FromQuery] Guid hospitalId)
            => SendStaffRecord(hrEmployeeId, new RemoveHrEmployeeDocumentRequestModel { HospitalId = hospitalId, DocumentId = documentId });

        private async Task<ActionResult<HrStaffRecordResponseModel>> SendStaffRecord(Guid hrEmployeeId, HrStaffRecordCommand request)
        {
            if (request.HospitalId == Guid.Empty)
                return BadRequest(new HrStaffRecordResponseModel { Success = false, Message = "hospitalId is required." });
            request.HrEmployeeId = hrEmployeeId;
            request.CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = (HrStaffRecordResponseModel)(await _mediator.Send((object)request))!;
            if (result.Forbidden) return StatusCode(403, result);
            if (result.NotFound) return NotFound(result);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        // ─── Payroll ──────────────────────────────────────────────────────────
        [HttpPost("payroll/run")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<ActionResult<RunMonthlyPayrollResponseModel>> RunMonthlyPayroll(
            [FromQuery] Guid hospitalId,
            [FromQuery] int month,
            [FromQuery] int year)
        {
            var processedByUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;

            var request = new RunMonthlyPayrollRequestModel
            {
                HospitalId = hospitalId,
                Month = month,
                Year = year,
                ProcessedByUserId = processedByUserId
            };

            var result = await _mediator.Send(request);
            if (result.Success)
            {
                return Ok(result);
            }
            return BadRequest(result);
        }

        [HttpGet("payroll/run")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<ActionResult<GetHrPayrollRunsResponseModel>> GetPayrollRuns(
            [FromQuery] Guid hospitalId,
            [FromQuery] int? month = null,
            [FromQuery] int? year = null,
            [FromQuery] string? status = null,
            [FromQuery] int page = 1,
            [FromQuery] int take = 20)
        {
            var request = new GetHrPayrollRunsRequestModel
            {
                HospitalId = hospitalId,
                Month = month,
                Year = year,
                Status = status,
                PageNumber = page,
                PageSize = take
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        [HttpGet("payroll/export-bank")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<IActionResult> ExportBankFile(
            [FromQuery] Guid hrPayrollRunId,
            [FromQuery] string format = "HDFC")
        {
            var request = new ExportBankFileRequestModel
            {
                HrPayrollRunId = hrPayrollRunId,
                BankFormat = format,
                // Always the caller's own identity, never client-supplied: the handler authorizes against the
                // hospital that owns the run (this request carries no hospitalId for HospitalAccessFilter).
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);

            if (result.Success && result.FileBytes != null)
            {
                return File(result.FileBytes, result.ContentType!, result.FileName);
            }
            return BadRequest(result.Message);
        }

        [HttpGet("payroll/{hrPayrollRunId}/payslips")]
        public async Task<IActionResult> GetPayslipsByRun(Guid hrPayrollRunId)
        {
            var request = new GetPayslipsByRunRequestModel 
            { 
                HrPayrollRunId = hrPayrollRunId,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        /// <summary>Unsettled attendance behind a payroll run, shown before it is approved.</summary>
        [HttpGet("payroll/{hrPayrollRunId}/check")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<IActionResult> CheckPayroll(Guid hrPayrollRunId)
        {
            var result = await _mediator.Send(new GetPayrollCheckRequestModel
            {
                HrPayrollRunId = hrPayrollRunId,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            });
            return result.Success ? Ok(result) : BadRequest(result);
        }

        [HttpPost("payroll/{hrPayrollRunId}/dispatch")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<IActionResult> DispatchPayslips(Guid hrPayrollRunId)
        {
            var result = await _mediator.Send(new DispatchPayslipsRequestModel
            {
                HrPayrollRunId = hrPayrollRunId,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            });
            if (!result.Success)
            {
                return BadRequest(result);
            }
            return Ok(result);
        }

        // ─── Income-tax profile (Track A TDS) ──────────────────────────────────
        [HttpPut("employees/{hrEmployeeId}/tax-profile")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<ActionResult<UpdateEmployeeTaxProfileResponseModel>> UpdateTaxProfile(
            Guid hrEmployeeId, [FromBody] UpdateEmployeeTaxProfileRequestModel request)
        {
            if (request.HospitalId == Guid.Empty)
                return BadRequest(new { Message = "hospitalId is required." });
            request.HrEmployeeId = hrEmployeeId;
            request.LoggedInUserName = User.Identity?.Name;
            var result = await _mediator.Send(request);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        // ─── Consultant Fee Config (Track B payroll) ───────────────────────────
        [HttpGet("consultant-fee-config/{hrEmployeeId}")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<ActionResult<GetConsultantFeeConfigResponseModel>> GetConsultantFeeConfig(Guid hrEmployeeId)
        {
            var result = await _mediator.Send(new GetConsultantFeeConfigRequestModel { HrEmployeeId = hrEmployeeId });
            return Ok(result);
        }

        [HttpPut("consultant-fee-config/{hrEmployeeId}")]
        [RequiresPermission("hr.manage_payroll")]
        public async Task<ActionResult<UpsertConsultantFeeConfigResponseModel>> UpsertConsultantFeeConfig(
            Guid hrEmployeeId, [FromBody] UpsertConsultantFeeConfigRequestModel request)
        {
            request.HrEmployeeId = hrEmployeeId;
            request.LoggedInUserName = User.Identity?.Name;
            var result = await _mediator.Send(request);
            return result.IsSuccess ? Ok(result) : BadRequest(result);
        }

        // ─── My HR (everyone) ─────────────────────────────────────────────────

        /// <summary>The caller's own HR page: leave left, their requests, the month's attendance and the coming week's duties.</summary>
        [HttpGet("me")]
        [EasyHMSAPI.Api.Common.OpenToEveryLogin]
        public async Task<ActionResult<GetMyHrResponseModel>> GetMyHr([FromQuery] Guid hospitalId, [FromQuery] int? year = null, [FromQuery] int? month = null)
        {
            var result = await _mediator.Send(new GetMyHrRequestModel
            {
                HospitalId = hospitalId,
                Year = year,
                Month = month,
                CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty,
            });
            return Ok(result);
        }

        /// <summary>Apply for one's own leave. It goes to an HR manager, an HR manager's goes to the Admin doctor, and the Admin doctor's is recorded.</summary>
        [HttpPost("me/leave-requests")]
        [EasyHMSAPI.Api.Common.OpenToEveryLogin]
        public async Task<ActionResult<ApplyHrLeaveResponseModel>> ApplyMyLeave([FromBody] ApplyHrLeaveRequestModel request)
        {
            request.CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            request.SelfService = true;
            request.HrEmployeeId = Guid.Empty;
            var result = await _mediator.Send(request);
            if (result.NotFound) return NotFound(result);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        /// <summary>Withdraw one's own leave request while it is still waiting.</summary>
        [HttpPost("me/leave-requests/{leaveId:guid}/cancel")]
        [EasyHMSAPI.Api.Common.OpenToEveryLogin]
        public async Task<ActionResult<SimpleHrResponseModel>> CancelMyLeave(Guid leaveId)
        {
            var result = await _mediator.Send(new CancelMyHrLeaveRequestModel
            {
                LeaveId = leaveId,
                CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty,
            });
            return result.Success ? Ok(result) : BadRequest(result);
        }

        // ─── Who can do what (Admin doctor) ───────────────────────────────────

        [HttpGet("access")]
        public async Task<ActionResult<GetHrAccessResponseModel>> GetAccess([FromQuery] Guid hospitalId)
        {
            var result = await _mediator.Send(new GetHrAccessRequestModel
            {
                HospitalId = hospitalId,
                CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty,
            });
            return result.Forbidden ? StatusCode(403, result) : Ok(result);
        }

        /// <summary>The Admin doctor sets which HR switches one person holds; an empty list takes them off HR management.</summary>
        [HttpPut("access/{userId:guid}")]
        public async Task<ActionResult<GetHrAccessResponseModel>> SetAccess(Guid userId, [FromQuery] Guid hospitalId, [FromBody] SetHrAccessRequestModel request)
        {
            request.HospitalId = hospitalId;
            request.TargetUserId = userId;
            request.CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            if (result.Forbidden) return StatusCode(403, result);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        // ─── Leaves & Roster ──────────────────────────────────────────────────

        [HttpGet("leave-requests")]
        public async Task<ActionResult<GetHrLeaveRequestsResponseModel>> GetLeaveRequests(
            [FromQuery] Guid? hospitalId,
            [FromQuery] Guid? employeeId,
            [FromQuery] string? status)
        {
            var request = new GetHrLeaveRequestsRequestModel
            {
                HospitalId = hospitalId,
                EmployeeId = employeeId,
                Status = status,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        /// <summary>Enters a leave application for a staff member; it waits for approval like any other.</summary>
        [HttpPost("leave-requests")]
        [RequiresPermission("hr.manage_leaves", "hr.manage_employees")]
        public async Task<ActionResult<ApplyHrLeaveResponseModel>> ApplyLeave([FromBody] ApplyHrLeaveRequestModel request)
        {
            request.CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            if (result.Forbidden) return StatusCode(403, result);
            if (result.NotFound) return NotFound(result);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        [HttpPut("leave-requests/{leaveId}/status")]
        [RequiresPermission("hr.manage_leaves")]
        public async Task<ActionResult<DecideHrLeaveResponseModel>> DecideLeave(
            Guid leaveId,
            [FromBody] DecideHrLeaveRequestModel request)
        {
            request.LeaveId = leaveId;
            request.ApprovedByUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            if (result.Success)
            {
                return Ok(result);
            }
            return BadRequest(result);
        }


        [HttpGet("leave-balances")]
        public async Task<ActionResult<GetHrLeaveBalanceResponseModel>> GetLeaveBalance(
            [FromQuery] Guid employeeId,
            [FromQuery] int? year)
        {
            var request = new GetHrLeaveBalanceRequestModel
            {
                EmployeeId = employeeId,
                Year = year,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        [HttpGet("shifts")]
        public async Task<ActionResult<GetHrHospitalShiftsResponseModel>> GetShifts(
            [FromQuery] Guid hospitalId)
        {
            // Shifts are public knowledge across the hospital generally
            var request = new GetHrHospitalShiftsRequestModel { HospitalId = hospitalId };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        [HttpPost("shifts")]
        [RequiresPermission("hr.manage_roster")]
        public Task<ActionResult<HrRosterResponseModel>> CreateShift([FromBody] SaveHrShiftRequestModel request)
        {
            request.HrHospitalShiftId = null;
            return SendRoster(request);
        }

        [HttpPut("shifts/{shiftId:guid}")]
        [RequiresPermission("hr.manage_roster")]
        public Task<ActionResult<HrRosterResponseModel>> UpdateShift(Guid shiftId, [FromBody] SaveHrShiftRequestModel request)
        {
            request.HrHospitalShiftId = shiftId;
            return SendRoster(request);
        }

        /// <summary>Puts a staff member on a shift for the given dates (replacing a scheduled duty on any of them).</summary>
        [HttpPost("rosters")]
        [RequiresPermission("hr.manage_roster")]
        public async Task<ActionResult<HrRosterResponseModel>> AssignRoster([FromBody] AssignHrRosterRequestModel request)
        {
            request.CallerName = await UserContextHelper.GetCurrentUserFullNameAsync(HttpContext);
            return await SendRoster(request);
        }

        [HttpDelete("rosters/{rosterId:guid}")]
        [RequiresPermission("hr.manage_roster")]
        public Task<ActionResult<HrRosterResponseModel>> RemoveRoster(Guid rosterId, [FromQuery] Guid hospitalId)
            => SendRoster(new RemoveHrRosterRequestModel { HospitalId = hospitalId, HrDutyRosterId = rosterId });

        private async Task<ActionResult<HrRosterResponseModel>> SendRoster(IRequest<HrRosterResponseModel> request)
        {
            var caller = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            switch (request)
            {
                case SaveHrShiftRequestModel r: r.CallerUserId = caller; break;
                case AssignHrRosterRequestModel r: r.CallerUserId = caller; break;
                case RemoveHrRosterRequestModel r: r.CallerUserId = caller; break;
            }
            var result = await _mediator.Send(request);
            if (result.Forbidden) return StatusCode(403, result);
            if (result.NotFound) return NotFound(result);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        [HttpGet("rosters")]
        public async Task<ActionResult<GetHrDutyRostersResponseModel>> GetDutyRosters(
            [FromQuery] Guid hospitalId,
            [FromQuery] DateTime startDate,
            [FromQuery] DateTime endDate)
        {
            var request = new GetHrDutyRostersRequestModel
            {
                HospitalId = hospitalId,
                StartDate = startDate,
                EndDate = endDate,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        [HttpGet("attendance-today")]
        public async Task<ActionResult<GetHrAttendanceTodayResponseModel>> GetAttendanceToday(
            [FromQuery] Guid hospitalId,
            [FromQuery] DateTime date)
        {
            var request = new GetHrAttendanceTodayRequestModel
            {
                HospitalId = hospitalId,
                Date = DateOnly.FromDateTime(date),
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        // ─── Attendance ───────────────────────────────────────────────────────
        // Biometric device scans are received by BiometricIngestController (per-device credentials) and
        // ZktecoPushController; devices are managed in HrBiometricController.

        /// <summary>Everyone on one day: who is in, who has left and who has not punched.</summary>
        [HttpGet("attendance/day")]
        [RequiresPermission("hr.view_dashboard", "hr.manage_attendance", "hr.manage_employees")]
        public async Task<ActionResult<GetAttendanceDayResponseModel>> GetAttendanceDay([FromQuery] Guid hospitalId, [FromQuery] DateOnly date)
            => Ok(await _mediator.Send(new GetAttendanceDayRequestModel { HospitalId = hospitalId, Date = date }));

        /// <summary>Days of the month with a missing punch, to settle before payroll.</summary>
        [HttpGet("attendance/to-fix")]
        [RequiresPermission("hr.view_dashboard", "hr.manage_attendance", "hr.manage_employees")]
        public async Task<ActionResult<GetAttendanceToFixResponseModel>> GetAttendanceToFix([FromQuery] Guid hospitalId, [FromQuery] int year, [FromQuery] int month)
            => Ok(await _mediator.Send(new GetAttendanceToFixRequestModel { HospitalId = hospitalId, Year = year, Month = month }));

        /// <summary>Gives staff a login that opens only their own leave and attendance.</summary>
        [HttpPost("staff-logins")]
        [RequiresPermission("hr.manage_employees")]
        public async Task<ActionResult<GiveStaffLoginsResponseModel>> GiveStaffLogins([FromBody] GiveStaffLoginsRequestModel request)
        {
            request.CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            if (result.Forbidden) return StatusCode(403, result);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        /// <summary>One person's leave and attendance for a month, for HR.</summary>
        [HttpGet("employees/{employeeId:guid}/leave-and-attendance")]
        [RequiresPermission("hr.view_dashboard", "hr.manage_attendance", "hr.manage_employees", "hr.manage_leaves")]
        public async Task<ActionResult<GetMyHrResponseModel>> GetStaffHr(Guid employeeId, [FromQuery] Guid hospitalId, [FromQuery] int? year = null, [FromQuery] int? month = null)
        {
            var result = await _mediator.Send(new GetStaffHrRequestModel
            {
                HospitalId = hospitalId,
                HrEmployeeId = employeeId,
                Year = year,
                Month = month,
                CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty,
            });
            return result.Success ? Ok(result) : NotFound(result);
        }

        [HttpGet("weekly-offs")]
        [RequiresPermission("hr.view_dashboard", "hr.manage_attendance", "hr.manage_employees")]
        public async Task<ActionResult<GetHrWeeklyOffsResponseModel>> GetWeeklyOffs([FromQuery] Guid hospitalId)
            => Ok(await _mediator.Send(new GetHrWeeklyOffsRequestModel { HospitalId = hospitalId }));

        [HttpPut("employees/{employeeId:guid}/weekly-off")]
        [RequiresPermission("hr.manage_employees")]
        public async Task<ActionResult<HrStaffRecordResponseModel>> SetWeeklyOff(Guid employeeId, [FromBody] SetHrWeeklyOffRequestModel request)
        {
            request.HrEmployeeId = employeeId;
            request.CallerUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            if (result.Forbidden) return StatusCode(403, result);
            if (result.NotFound) return NotFound(result);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        [HttpGet("attendance/exceptions")]
        [RequiresPermission("hr.view_dashboard")]
        public async Task<ActionResult<GetAttendanceExceptionsResponseModel>> GetExceptions(
            [FromQuery] Guid hospitalId,
            [FromQuery] DateTime startDate,
            [FromQuery] DateTime endDate)
        {
            var request = new GetAttendanceExceptionsRequestModel
            {
                HospitalId = hospitalId,
                StartDate = startDate,
                EndDate = endDate
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        [HttpPut("attendance/{employeeId}/override")]
        [RequiresPermission("hr.manage_attendance")]
        public async Task<ActionResult<SetAttendanceOverrideResponseModel>> SetAttendanceOverride(
            Guid employeeId, [FromBody] SetAttendanceOverrideRequestModel request)
        {
            request.HrEmployeeId = employeeId;
            request.LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        // ─── Payroll calendar policy (weekly offs / holidays payable) ──────────
        [HttpGet("payroll-settings")]
        [RequiresPermission("hr.manage_employees", "hr.view_dashboard")]
        public async Task<ActionResult<GetPayrollSettingsResponseModel>> GetPayrollSettings([FromQuery] Guid hospitalId, [FromQuery] int? year = null)
        {
            var result = await _mediator.Send(new GetPayrollSettingsRequestModel { HospitalId = hospitalId, Year = year });
            return Ok(result);
        }

        [HttpPut("payroll-settings")]
        [RequiresPermission("hr.manage_employees")]
        public async Task<ActionResult<SimpleHrResponseModel>> SavePayrollSettings([FromQuery] Guid hospitalId, [FromBody] PayrollSettingsDto settings)
        {
            var result = await _mediator.Send(new SavePayrollSettingsRequestModel
            {
                HospitalId = hospitalId,
                UserId = UserContextHelper.GetUserId(User) ?? Guid.Empty,
                Settings = settings ?? new PayrollSettingsDto(),
            });
            return Ok(result);
        }

        [HttpPost("holidays")]
        [RequiresPermission("hr.manage_employees")]
        public async Task<ActionResult<SimpleHrResponseModel>> AddHoliday([FromQuery] Guid hospitalId, [FromBody] AddHolidayRequestModel request)
        {
            request.HospitalId = hospitalId;
            request.UserId = UserContextHelper.GetUserId(User) ?? Guid.Empty;
            var result = await _mediator.Send(request);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        [HttpDelete("holidays/{holidayId:guid}")]
        [RequiresPermission("hr.manage_employees")]
        public async Task<ActionResult<SimpleHrResponseModel>> DeleteHoliday([FromQuery] Guid hospitalId, Guid holidayId)
        {
            var result = await _mediator.Send(new DeleteHolidayRequestModel { HospitalId = hospitalId, HrHolidayId = holidayId });
            return result.Success ? Ok(result) : NotFound(result);
        }

        // ─── Dashboard & KPI ──────────────────────────────────────────────────
        [HttpGet("kpi-summary")]
        [RequiresPermission("hr.view_dashboard")]
        public async Task<ActionResult<GetHrKpiSummaryResponseModel>> GetKpiSummary([FromQuery] Guid hospitalId)
        {
            var request = new GetHrKpiSummaryRequestModel 
            { 
                HospitalId = hospitalId,
                LoggedInUserId = UserContextHelper.GetUserId(User) ?? Guid.Empty
            };
            var result = await _mediator.Send(request);
            return Ok(result);
        }

        [HttpGet("license-alerts")]
        [RequiresPermission("hr.view_dashboard")]
        public async Task<ActionResult<GetLicenseExpiryAlertsResponseModel>> GetLicenseAlerts([FromQuery] Guid hospitalId)
        {
            var request = new GetLicenseExpiryAlertsRequestModel { HospitalId = hospitalId };
            var result = await _mediator.Send(request);
            return Ok(result);
        }
    }
}
