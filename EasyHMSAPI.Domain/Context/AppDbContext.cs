using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using EasyHMSAPI.Domain.Entities;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace EasyHMSAPI.Domain.Context
{
    [ExcludeFromCodeCoverage]
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        // Against SQL Server this call is translated straight to the real T-SQL SOUNDEX() —
        // this body never executes there. EF Core's InMemory test provider instead evaluates
        // DbFunction calls in-process, so without a real implementation here any query using
        // this predicate throws NotSupportedException under InMemory tests. Standard Soundex
        // algorithm (first letter + up to 3 digit codes, collapsing adjacent duplicate codes).
        [DbFunction("SOUNDEX", IsBuiltIn = true)]
        public static string Soundex(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            static char Code(char c) => c switch
            {
                'B' or 'F' or 'P' or 'V' => '1',
                'C' or 'G' or 'J' or 'K' or 'Q' or 'S' or 'X' or 'Z' => '2',
                'D' or 'T' => '3',
                'L' => '4',
                'M' or 'N' => '5',
                'R' => '6',
                _ => '0',
            };

            var letters = input.ToUpperInvariant().Where(char.IsLetter).ToArray();
            if (letters.Length == 0) return string.Empty;

            var result = new char[4];
            result[0] = letters[0];
            var resultLength = 1;
            var lastCode = Code(letters[0]);

            for (var i = 1; i < letters.Length && resultLength < 4; i++)
            {
                var code = Code(letters[i]);
                if (code != '0' && code != lastCode)
                {
                    result[resultLength++] = code;
                }
                if (letters[i] != 'H' && letters[i] != 'W')
                {
                    lastCode = code;
                }
            }

            for (; resultLength < 4; resultLength++) result[resultLength] = '0';
            return new string(result);
        }


        public DbSet<LookupType> LookupTypes { get; set; }
        public DbSet<LookupMaster> LookupMasters { get; set; }
        public DbSet<LookupPersonal> LookupPersonals { get; set; }
        public DbSet<DoctorPreferredMedicine> DoctorPreferredMedicines { get; set; }
        public DbSet<MedicineMaster> MedicineMaster { get; set; }
        public DbSet<RxNormIngredientCache> RxNormIngredientCache { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<UserAuth> UserAuths { get; set; }
        public DbSet<PublicPatientAuth> PublicPatientAuths { get; set; }
        public DbSet<PendingSignup> PendingSignups { get; set; }
        public DbSet<PendingSignupSend> PendingSignupSends { get; set; }
        public DbSet<PendingContactChange> PendingContactChanges { get; set; }
        public DbSet<UserContactChangeLog> UserContactChangeLogs { get; set; }
        public DbSet<PatientDetailChangeLog> PatientDetailChangeLogs { get; set; }
        public DbSet<UserTokenRevocation> UserTokenRevocations { get; set; }
        public DbSet<WebsiteVisit> WebsiteVisits { get; set; }
        public DbSet<AnalyticsEvent> AnalyticsEvents { get; set; }
        public DbSet<HospitalLead> HospitalLeads { get; set; }
        public DbSet<PatientHealthLockerDocument> PatientHealthLockerDocuments { get; set; }
        public DbSet<PatientAccountProfile> PatientAccountProfiles { get; set; }
        public DbSet<PatientFamilyMember> PatientFamilyMembers { get; set; }
        public DbSet<HospitalVisitGuide> HospitalVisitGuides { get; set; }
        public DbSet<AppointmentJourney> AppointmentJourneys { get; set; }
        public DbSet<HospitalEmergencySetting> HospitalEmergencySettings { get; set; }
        public DbSet<EmergencyAlert> EmergencyAlerts { get; set; }
        public DbSet<PatientAppProfile> PatientAppProfiles { get; set; }
        public DbSet<PatientAppDevice> PatientAppDevices { get; set; }
        public DbSet<UserProfile> UserProfiles { get; set; }
        public DbSet<Role> Roles { get; set; }
        public DbSet<RolePermission> RolePermissions { get; set; }
        public DbSet<UserRole> UserRoles { get; set; }
        public DbSet<Hospital> Hospitals { get; set; }
        public DbSet<HospitalChain> HospitalChains { get; set; }
        public DbSet<HospitalUser> HospitalUsers { get; set; }
        public DbSet<HospitalProfileStatus> HospitalProfileStatuses { get; set; }
        public DbSet<HospitalSetting> HospitalSettings { get; set; }
        public DbSet<Department> Departments { get; set; }
        public DbSet<HospitalDepartmentMapping> HospitalDepartmentMappings { get; set; }
        public DbSet<Specialization> Specializations { get; set; }
        public DbSet<MedicalQualificationType> MedicalQualificationTypes { get; set; }
        public DbSet<MedicalSpeciality> MedicalSpecialities { get; set; }
        public DbSet<MedicalSpecialityFeeder> MedicalSpecialityFeeders { get; set; }
        public DbSet<Doctor> Doctors { get; set; }
        public DbSet<DoctorDepartment> DoctorDepartments { get; set; }
        public DbSet<DoctorSpecialization> DoctorSpecializations { get; set; }
        public DbSet<DoctorReview> DoctorReviews { get; set; }
        public DbSet<PrescriptionHeaderFooter> PrescriptionHeaderFooters { get; set; }
        public DbSet<UserInvitation> UserInvitations { get; set; }
        public DbSet<DoctorShiftTemplate> DoctorShiftTemplates { get; set; }
        public DbSet<DoctorShiftOverride> DoctorShiftOverrides { get; set; }
        public DbSet<DoctorTimeOff> DoctorTimeOffs { get; set; }
        public DbSet<Appointment> Appointments { get; set; }
        public DbSet<AppointmentToken> AppointmentTokens { get; set; }
        public DbSet<AppointmentVitals> AppointmentVitals { get; set; }
        public DbSet<DoctorQueue> DoctorQueues { get; set; }
        public DbSet<PatientRegistration> PatientRegistrations { get; set; }
        public DbSet<StatusMaster> StatusMasters { get; set; }
        public DbSet<PrescriptionSetting> PrescriptionSettings { get; set; }
        public DbSet<DoctorSectionPreference> DoctorSectionPreferences { get; set; }
        public DbSet<DoctorPrescriptionFieldConfig> DoctorPrescriptionFieldConfigs { get; set; }
        public DbSet<DoctorDischargeFieldConfig> DoctorDischargeFieldConfigs { get; set; }
        public DbSet<DischargeSetting> DischargeSettings { get; set; }
        public DbSet<DischargeTemplate> DischargeTemplate { get; set; }
        public DbSet<UserStatus> UserStatuses { get; set; }
        public DbSet<UserHistory> UserHistories { get; set; }
        public DbSet<PrescriptionAttachment> PrescriptionAttachments { get; set; }
        public DbSet<PrescriptionDrawing> PrescriptionDrawings { get; set; }
        public DbSet<OTPlan> OTPlans { get; set; }
        public DbSet<PackageType> PackageTypes { get; set; }
        public DbSet<OTPlanPackageType> OTPlanPackageTypes { get; set; }
        public DbSet<OrderSet> OrderSets { get; set; }
        public DbSet<AdmissionReferral> AdmissionReferrals { get; set; }
        public DbSet<AdmissionReferralStatusHistory> AdmissionReferralStatusHistories { get; set; }
        public DbSet<AdmissionReferralComment> AdmissionReferralComment { get; set; }
        public DbSet<Prescription> Prescription { get; set; }
        public DbSet<PrescriptionMedicine> PrescriptionMedicine { get; set; }
        public DbSet<PrescriptionInvestigation> PrescriptionInvestigation { get; set; }
        public DbSet<InvoicePrintSettings> InvoicePrintSettings { get; set; }
        public DbSet<BillingPolicy> BillingPolicy { get; set; }
        public DbSet<Referrer> Referrers { get; set; }
        public DbSet<NumberSeries> NumberSeries { get; set; }
        public DbSet<ChargeMaster> ChargeMaster { get; set; }
        public DbSet<BedMaster> BedMaster { get; set; }
        public DbSet<Room> Room { get; set; }
        public DbSet<Encounter> Encounter { get; set; }
        public DbSet<BillingChargeEvent> BillingChargeEvent { get; set; }
        public DbSet<BillingPayment> BillingPayment { get; set; }
        public DbSet<BillingInvoice> BillingInvoice { get; set; }
        public DbSet<BillingInvoiceChargeEvent> BillingInvoiceChargeEvent { get; set; }
        public DbSet<BillingPaymentAllocation> BillingPaymentAllocation { get; set; }
        public DbSet<BillingPaymentAllocationCharge> BillingPaymentAllocationCharge { get; set; }
        public DbSet<DiscountApproval> DiscountApproval { get; set; }
        public DbSet<CreditApproval> CreditApproval { get; set; }
        public DbSet<Expense> Expenses { get; set; }
        public DbSet<DoctorFee> DoctorFees { get; set; }
        public DbSet<Alert> Alert { get; set; }
        public DbSet<Admission> Admission { get; set; }
        public DbSet<AdmissionCoverage> AdmissionCoverage { get; set; }
        public DbSet<AdmissionStatusHistory> AdmissionStatusHistory { get; set; }
        public DbSet<DischargeSummary> DischargeSummary { get; set; }
        public DbSet<DischargeSummaryAudit> DischargeSummaryAudit { get; set; }
        public DbSet<DischargeMedication> DischargeMedication { get; set; }
        public DbSet<BedAssignment> BedAssignment { get; set; }
        public DbSet<AdmissionDoctorAssignment> AdmissionDoctorAssignment { get; set; }
        public DbSet<NurseShiftAssignment> NurseShiftAssignment { get; set; }
        public DbSet<PatientNurseAssignment> PatientNurseAssignment { get; set; }
        public DbSet<AdmissionReferrerAssignment> AdmissionReferrerAssignment { get; set; }
        public DbSet<AdmissionDocument> AdmissionDocument { get; set; }
        public DbSet<ClinicalOrder> ClinicalOrder { get; set; }
        public DbSet<ClinicalOrderLine> ClinicalOrderLine { get; set; }
        public DbSet<MedicationAdministration> MedicationAdministration { get; set; }
        public DbSet<AdmissionDayBill> AdmissionDayBill { get; set; }
        public DbSet<AdmissionDayBillLine> AdmissionDayBillLine { get; set; }
        public DbSet<ConsentRecord> ConsentRecord { get; set; }
        public DbSet<ConsentTemplate> ConsentTemplate { get; set; }
        public DbSet<AbhaAccount> AbhaAccount { get; set; }
        public DbSet<AbhaConsent> AbhaConsent { get; set; }
        public DbSet<AbdmProfileShare> AbdmProfileShares { get; set; }
        public DbSet<NhcxLedgerEntry> NhcxLedger { get; set; }
        public DbSet<NhcxFacility> NhcxFacilities { get; set; }
        public DbSet<NhcxCounter> NhcxCounters { get; set; }
        public DbSet<NhcxClaim> NhcxClaims { get; set; }
        public DbSet<NhcxClaimPlan> NhcxClaimPlans { get; set; }
        public DbSet<NhcxClaimAuth> NhcxClaimAuths { get; set; }
        public DbSet<NhcxClaimPlanBenefit> NhcxClaimPlanBenefits { get; set; }
        public DbSet<NhcxClaimPlanForm> NhcxClaimPlanForms { get; set; }
        public DbSet<NhcxClaimAuthItem> NhcxClaimAuthItems { get; set; }
        public DbSet<NhcxClaimAuthRequirement> NhcxClaimAuthRequirements { get; set; }
        public DbSet<NhcxClaimLine> NhcxClaimLines { get; set; }
        public DbSet<NhcxClaimDiagnosis> NhcxClaimDiagnoses { get; set; }
        public DbSet<NhcxClaimCareTeam> NhcxClaimCareTeams { get; set; }
        public DbSet<NhcxClaimFormAnswer> NhcxClaimFormAnswers { get; set; }
        public DbSet<NhcxClaimDocument> NhcxClaimDocuments { get; set; }
        public DbSet<NhcxBiometricAuth> NhcxBiometricAuths { get; set; }
        public DbSet<NhcxClaimPreauth> NhcxClaimPreauths { get; set; }
        public DbSet<NhcxClaimPredetermination> NhcxClaimPredeterminations { get; set; }
        public DbSet<NhcxClaimSubmission> NhcxClaimSubmissions { get; set; }
        public DbSet<NhcxClaimPayment> NhcxClaimPayments { get; set; }
        public DbSet<NhcxClaimPaymentDetail> NhcxClaimPaymentDetails { get; set; }
        public DbSet<NhcxClaimQuery> NhcxClaimQueries { get; set; }
        public DbSet<NhcxClaimAdjudication> NhcxClaimAdjudications { get; set; }
        public DbSet<NhcxClaimEnquiry> NhcxClaimEnquiries { get; set; }
        public DbSet<NhcxParticipant> NhcxParticipants { get; set; }
        public DbSet<NhcxPayerConfig> NhcxPayerConfigs { get; set; }
        public DbSet<MagicLoginToken> MagicLoginTokens { get; set; }
        public DbSet<AbdmFacility> AbdmFacilities { get; set; }
        public DbSet<AbdmExchange> AbdmExchanges { get; set; }
        public DbSet<AbdmInbound> AbdmInbounds { get; set; }
        public DbSet<AbdmCareContext> AbdmCareContexts { get; set; }
        public DbSet<AbdmLinkToken> AbdmLinkTokens { get; set; }
        public DbSet<AbdmLinkRequest> AbdmLinkRequests { get; set; }
        public DbSet<AbdmConsent> AbdmConsents { get; set; }
        public DbSet<AbdmDataTransfer> AbdmDataTransfers { get; set; }
        public DbSet<AbdmReceivedRecord> AbdmReceivedRecords { get; set; }
        public DbSet<VitalReading> VitalReading { get; set; }
        public DbSet<FluidEntry> FluidEntry { get; set; }
        public DbSet<GlucoseReading> GlucoseReading { get; set; }
        public DbSet<NursingAssessment> NursingAssessment { get; set; }
        public DbSet<RoundNote> RoundNote { get; set; }
        public DbSet<ShiftHandoverNote> ShiftHandoverNote { get; set; }
        public DbSet<NursingCarePlanItem> NursingCarePlanItem { get; set; }
        public DbSet<RestraintOrder> RestraintOrder { get; set; }
        public DbSet<HospitalSubscription> HospitalSubscriptions { get; set; }
        public DbSet<HospitalSubscriptionPayment> HospitalSubscriptionPayments { get; set; }
        public DbSet<PlatformSetting> PlatformSetting { get; set; }
        public DbSet<HospitalFreeTierLimit> HospitalFreeTierLimit { get; set; }
        public DbSet<HospitalMonthlyUsage> HospitalMonthlyUsage { get; set; }
        public DbSet<Store> Store { get; set; }
        public DbSet<Batch> Batch { get; set; }
        public DbSet<StockLevel> StockLevel { get; set; }
        public DbSet<Vendor> Vendor { get; set; }
        public DbSet<Equipment> Equipment { get; set; }
        public DbSet<MaintenanceLog> MaintenanceLog { get; set; }
        public DbSet<Indent> Indent { get; set; }
        public DbSet<IndentLine> IndentLine { get; set; }
        public DbSet<PurchaseOrder> PurchaseOrder { get; set; }
        public DbSet<PurchaseOrderLine> PurchaseOrderLine { get; set; }
        public DbSet<GoodsReceiptNote> GoodsReceiptNote { get; set; }
        public DbSet<GoodsReceiptNoteLine> GoodsReceiptNoteLine { get; set; }
        public DbSet<NarcoticRegisterEntry> NarcoticRegisterEntry { get; set; }
        public DbSet<PatientAllergy> PatientAllergy { get; set; }
        public DbSet<DrugInteraction> DrugInteraction { get; set; }
        public DbSet<DrugScheduleRegisterEntry> DrugScheduleRegisterEntry { get; set; }
        public DbSet<PharmacyPrintSettings> PharmacyPrintSettings { get; set; }
        public DbSet<Molecule> Molecule { get; set; }
        public DbSet<SaltComposition> SaltComposition { get; set; }
        public DbSet<SaltCompositionComponent> SaltCompositionComponent { get; set; }
        public DbSet<PharmacyReturn> PharmacyReturn { get; set; }
        public DbSet<PharmacyReturnLine> PharmacyReturnLine { get; set; }
        public DbSet<VendorReturnNote> VendorReturnNote { get; set; }
        public DbSet<VendorReturnLine> VendorReturnLine { get; set; }
        public DbSet<ColdChainTempLog> ColdChainTempLog { get; set; }
        public DbSet<InventoryItem> InventoryItem { get; set; }
        public DbSet<InventoryMovement> InventoryMovement { get; set; }
        public DbSet<BloodBag> BloodBag { get; set; }
        public DbSet<TransfusionEvent> TransfusionEvent { get; set; }
        public DbSet<OperationTheatre> OperationTheatre { get; set; }
        public DbSet<SurgeryCase> SurgeryCase { get; set; }
        public DbSet<SurgeryStatusHistory> SurgeryStatusHistory { get; set; }
        public DbSet<OTBooking> OTBooking { get; set; }
        public DbSet<PreOpAssessment> PreOpAssessment { get; set; }
        public DbSet<SurgicalSafetyChecklist> SurgicalSafetyChecklist { get; set; }
        public DbSet<IntraOpRecord> IntraOpRecord { get; set; }
        public DbSet<IntraOpItemUsage> IntraOpItemUsage { get; set; }
        public DbSet<InstrumentSet> InstrumentSet { get; set; }
        public DbSet<SterilizationCycle> SterilizationCycle { get; set; }
        public DbSet<SterilizationCycleItem> SterilizationCycleItem { get; set; }
        public DbSet<InstrumentSetMovement> InstrumentSetMovement { get; set; }
        public DbSet<IcuLevelOfCare> IcuLevelOfCare { get; set; }
        public DbSet<ApacheIIScore> ApacheIIScore { get; set; }
        public DbSet<SofaScore> SofaScore { get; set; }
        public DbSet<VentilatorSettings> VentilatorSettings { get; set; }
        public DbSet<WeaningAssessment> WeaningAssessment { get; set; }
        public DbSet<EarlyWarningScore> EarlyWarningScore { get; set; }
        public DbSet<RapidResponseActivation> RapidResponseActivation { get; set; }
        public DbSet<ClinicalPredictionFeedback> ClinicalPredictionFeedback { get; set; }
        public DbSet<DeviceAssignment> DeviceAssignment { get; set; }
        public DbSet<DeviceCareBundleCheck> DeviceCareBundleCheck { get; set; }
        public DbSet<InfectionEvent> InfectionEvent { get; set; }
        public DbSet<ChargeMasterPayerRate> ChargeMasterPayerRate { get; set; }
        public DbSet<RoomClassRateMultiplier> RoomClassRateMultiplier { get; set; }
        public DbSet<ConsultantIncentiveLedger> ConsultantIncentiveLedger { get; set; }
        public DbSet<PublicApiClient> PublicApiClient { get; set; }
        public DbSet<HospitalLinkKey> HospitalLinkKeys { get; set; }
        public DbSet<HospitalLinkCall> HospitalLinkCalls { get; set; }
        public DbSet<HealthArticle> HealthArticles { get; set; }
        public DbSet<HealthWikiContributor> HealthWikiContributors { get; set; }
        public DbSet<HealthArticleRevision> HealthArticleRevisions { get; set; }
        public DbSet<HealthWikiAudit> HealthWikiAudits { get; set; }
        public DbSet<HealthWikiTopicRequest> HealthWikiTopicRequests { get; set; }
        // Unclaimed doctors on Doctor Dekho (never read by /public/doctors or partner booking).
        public DbSet<UnclaimedClinic> UnclaimedClinics { get; set; }
        public DbSet<UnclaimedDoctor> UnclaimedDoctors { get; set; }
        public DbSet<UnclaimedChamber> UnclaimedChambers { get; set; }
        public DbSet<AppointmentRequest> AppointmentRequests { get; set; }
        public DbSet<AppointmentRequestEvent> AppointmentRequestEvents { get; set; }
        public DbSet<ClinicRequestLink> ClinicRequestLinks { get; set; }
        public DbSet<UnclaimedLead> UnclaimedLeads { get; set; }
        public DbSet<HelpCall> HelpCalls { get; set; }
        public DbSet<HelpCallEvent> HelpCallEvents { get; set; }
        public DbSet<DoctorClaim> DoctorClaims { get; set; }
        public DbSet<HealthArticleAccessLink> HealthArticleAccessLinks { get; set; }
        public DbSet<ContributorOtp> ContributorOtps { get; set; }
        public DbSet<HealthArticleReview> HealthArticleReviews { get; set; }
        public DbSet<HealthArticleLike> HealthArticleLikes { get; set; }
        public DbSet<HealthArticleCoAuthor> HealthArticleCoAuthors { get; set; }
        public DbSet<HealthArticleComment> HealthArticleComments { get; set; }
        public DbSet<HealthWikiFollower> HealthWikiFollowers { get; set; }
        public DbSet<HealthArticleTranslation> HealthArticleTranslations { get; set; }
        public DbSet<HealthArticleReaderComment> HealthArticleReaderComments { get; set; }
        public DbSet<HealthArticleReaderCommentReport> HealthArticleReaderCommentReports { get; set; }
        public DbSet<HealthArticleImage> HealthArticleImages { get; set; }
        public DbSet<HealthWikiNotification> HealthWikiNotifications { get; set; }
        public DbSet<HealthArticleStatDaily> HealthArticleStatDailies { get; set; }
        public DbSet<ContributorSession> ContributorSessions { get; set; }
        public DbSet<ContributorHandoff> ContributorHandoffs { get; set; }

        // ─── 1HR Suite — Hospital Workforce Management ────────────────────────
        public DbSet<HrEmployee> HrEmployee { get; set; }
        public DbSet<HrEmployeeCredential> HrEmployeeCredential { get; set; }
        public DbSet<HrVaccinationRecord> HrVaccinationRecord { get; set; }
        public DbSet<HrNeedleStickLog> HrNeedleStickLog { get; set; }
        public DbSet<HrEmployeeDocument> HrEmployeeDocument { get; set; }
        public DbSet<ChatConversation> ChatConversations { get; set; }
        public DbSet<ChatMember> ChatMembers { get; set; }
        public DbSet<ChatMessage> ChatMessages { get; set; }
        public DbSet<ChatMention> ChatMentions { get; set; }
        public DbSet<ChatPushSubscription> ChatPushSubscriptions { get; set; }
        public DbSet<ChatAlert> ChatAlerts { get; set; }
        public DbSet<HrHospitalShift> HrHospitalShift { get; set; }
        public DbSet<HrDutyRoster> HrDutyRoster { get; set; }
        public DbSet<HrAttendanceLog> HrAttendanceLog { get; set; }
        public DbSet<HrLeaveBalance> HrLeaveBalance { get; set; }
        public DbSet<HrLeaveRequest> HrLeaveRequest { get; set; }
        public DbSet<HrSalaryStructure> HrSalaryStructure { get; set; }
        public DbSet<HrConsultantFeeConfig> HrConsultantFeeConfig { get; set; }
        public DbSet<HrPayrollRun> HrPayrollRun { get; set; }
        public DbSet<HrPayrollSettings> HrPayrollSettings { get; set; }
        public DbSet<HrHoliday> HrHoliday { get; set; }
        public DbSet<HrEmployeeWeeklyOff> HrEmployeeWeeklyOff { get; set; }
        public DbSet<NursingShift> NursingShift { get; set; }
        public DbSet<DischargeSummaryCustomField> DischargeSummaryCustomField { get; set; }
        public DbSet<HrPayslip> HrPayslip { get; set; }
        public DbSet<HrBiometricDevice> HrBiometricDevice { get; set; }
        public DbSet<HrBiometricPunch> HrBiometricPunch { get; set; }
        public DbSet<HrEmployeeDeviceUser> HrEmployeeDeviceUser { get; set; }

        // Pathology
        public DbSet<PathologyTestMaster> PathologyTestMaster { get; set; }
        public DbSet<PathologyReportTemplate> PathologyReportTemplate { get; set; }
        public DbSet<PathologyOrder> PathologyOrder { get; set; }
        public DbSet<PathologyOrderLine> PathologyOrderLine { get; set; }
        public DbSet<PathologyResult> PathologyResult { get; set; }
        public DbSet<PathologyResultHistory> PathologyResultHistory { get; set; }
        public DbSet<PathologyReport> PathologyReport { get; set; }
        public DbSet<PathologyTokenQueue> PathologyTokenQueue { get; set; }
        public DbSet<LabConfiguration> LabConfiguration { get; set; }
        public DbSet<PathologyExternalLab> PathologyExternalLab { get; set; }
        public DbSet<PathologyReportKeyword> PathologyReportKeyword { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // An employee keeps a history of salary structures and consultant fee configs (payroll reads the latest
            // active row). By convention EF read the single-valued navigations as one-to-one, so saving a second
            // row made it delete the first. Map them as one-to-many and ignore the single navigations.
            modelBuilder.Entity<HrEmployee>().Ignore(e => e.SalaryStructure);
            modelBuilder.Entity<HrEmployee>().Ignore(e => e.ConsultantFeeConfig);
            modelBuilder.Entity<HrSalaryStructure>().HasOne(s => s.HrEmployee).WithMany().HasForeignKey(s => s.HrEmployeeId);
            modelBuilder.Entity<HrConsultantFeeConfig>().HasOne(c => c.HrEmployee).WithMany().HasForeignKey(c => c.HrEmployeeId);

            // Team chat: tell EF the foreign keys the SQL tables have, so it inserts a chat before its members and
            // messages, and a message before its tags. Without these it could save a tag first and SQL Server
            // refused it (any message with a tag failed). No navigations; nothing cascades.
            modelBuilder.Entity<ChatMember>().HasOne<ChatConversation>().WithMany().HasForeignKey(m => m.ChatConversationId).OnDelete(DeleteBehavior.NoAction);
            modelBuilder.Entity<ChatMessage>().HasOne<ChatConversation>().WithMany().HasForeignKey(m => m.ChatConversationId).OnDelete(DeleteBehavior.NoAction);
            modelBuilder.Entity<ChatMention>().HasOne<ChatMessage>().WithMany().HasForeignKey(m => m.ChatMessageId).OnDelete(DeleteBehavior.NoAction);

            modelBuilder.Entity<User>().ToTable("Users");
            modelBuilder.Entity<UserAuth>().ToTable("UserAuth");
            modelBuilder.Entity<UserProfile>().ToTable("UserProfiles");
            
            modelBuilder.Entity<Role>().ToTable("Roles");
            modelBuilder.Entity<RolePermission>().ToTable("RolePermissions");
            modelBuilder.Entity<UserRole>().ToTable("UserRoles");

            modelBuilder.Entity<Hospital>().ToTable("Hospitals");
            modelBuilder.Entity<Hospital>().HasIndex(h => h.HospitalCode).IsUnique().HasFilter("[HospitalCode] IS NOT NULL");
            modelBuilder.Entity<HospitalChain>().ToTable("HospitalChains");
            modelBuilder.Entity<HospitalUser>().ToTable("HospitalUsers");
            modelBuilder.Entity<HospitalProfileStatus>().ToTable("HospitalProfileStatus");
            modelBuilder.Entity<HospitalSetting>().ToTable("HospitalSettings");

            // GPS positions are DECIMAL(9,6) in the database. Without this, EF sends them with 2 decimal places and a saved map pin
            // moves by several hundred metres.
            modelBuilder.Entity<Hospital>().Property(h => h.Latitude).HasPrecision(9, 6);
            modelBuilder.Entity<Hospital>().Property(h => h.Longitude).HasPrecision(9, 6);
            modelBuilder.Entity<LabConfiguration>().Property(c => c.Latitude).HasPrecision(9, 6);
            modelBuilder.Entity<LabConfiguration>().Property(c => c.Longitude).HasPrecision(9, 6);

            modelBuilder.Entity<Department>().ToTable("Departments");
            modelBuilder.Entity<HospitalDepartmentMapping>().ToTable("HospitalDepartmentMappings");
            modelBuilder.Entity<Specialization>().ToTable("Specializations");

            modelBuilder.Entity<MedicalQualificationType>().ToTable("MedicalQualificationTypes");
            modelBuilder.Entity<MedicalSpeciality>(entity =>
            {
                entity.ToTable("MedicalSpecialities");
                entity.HasOne(m => m.QualificationType)
                      .WithMany(q => q.Specialities)
                      .HasForeignKey(m => m.QualificationTypeCode);
            });
            modelBuilder.Entity<MedicalSpecialityFeeder>(entity =>
            {
                entity.ToTable("MedicalSpecialityFeeders");
                entity.HasKey(f => new { f.SpecialityId, f.FeederSpecialityId });
                entity.HasOne(f => f.Speciality)
                    .WithMany(s => s.Feeders)
                    .HasForeignKey(f => f.SpecialityId)
                    .OnDelete(DeleteBehavior.NoAction);
                entity.HasOne(f => f.FeederSpeciality)
                    .WithMany(s => s.FeedsInto)
                    .HasForeignKey(f => f.FeederSpecialityId)
                    .OnDelete(DeleteBehavior.NoAction);
            });

            // Lookup entities
            modelBuilder.Entity<LookupType>().ToTable("LookupTypes");
            modelBuilder.Entity<LookupMaster>().ToTable("LookupMaster");
            modelBuilder.Entity<LookupPersonal>().ToTable("LookupPersonal");

            modelBuilder.Entity<PrescriptionAttachment>().ToTable("PrescriptionAttachment");

            // Keys and relationships for lookup entities
            modelBuilder.Entity<LookupType>().HasKey(e => e.LookupTypeId);
            modelBuilder.Entity<LookupMaster>().HasKey(e => e.LookupId);
            modelBuilder.Entity<LookupPersonal>().HasKey(e => e.PersonalId);
            modelBuilder.Entity<LookupPersonal>(entity =>
            {
                // Computed persisted column in DB: [NameLower] AS (LOWER([Name])) PERSISTED
                entity.Property(lp => lp.NameLower)
                      .HasComputedColumnSql("LOWER([Name])", stored: true);

                // Timestamp/rowversion column: prevent explicit insert/update values
                entity.Property(lp => lp.RowVersion)
                      .IsRowVersion();

                // Align column types with DB (do not force values; DB has defaults)
                entity.Property(lp => lp.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(lp => lp.ModifiedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<PrescriptionAttachment>(entity =>
            {
                entity.Property(pa => pa.RowVersion)
                      .IsRowVersion();
            });

            modelBuilder.Entity<Prescription>(entity =>             {
                entity.Property(p => p.RowVersion)
                      .IsRowVersion();
            });

            modelBuilder.Entity<PrescriptionMedicine>(entity =>
            {
                entity.Property(pm => pm.RowVersion)
                      .IsRowVersion();
            });

            modelBuilder.Entity<PrescriptionInvestigation>(entity =>
            {
                entity.Property(pi => pi.RowVersion)
                      .IsRowVersion();
            });

            modelBuilder.Entity<LookupMaster>()
                .HasOne(lm => lm.LookupType)
                .WithMany(lt => lt.LookupMasters)
                .HasForeignKey(lm => lm.LookupTypeId);

            modelBuilder.Entity<LookupPersonal>()
                .HasOne(lp => lp.LookupType)
                .WithMany(lt => lt.LookupPersonals)
                .HasForeignKey(lp => lp.LookupTypeId);

            modelBuilder.Entity<LookupPersonal>()
                .HasOne(lp => lp.MasterLookup)
                .WithMany(lm => lm.LookupPersonals)
                .HasForeignKey(lp => lp.MasterLookupId);

            // Configure LookupPersonal computed and generated columns
            modelBuilder.Entity<LookupPersonal>()
                .Property(lp => lp.NameLower)
                .HasComputedColumnSql(null)
                .ValueGeneratedOnAddOrUpdate();

            modelBuilder.Entity<LookupPersonal>()
                .Property(lp => lp.RowVersion)
                .IsRowVersion();

            modelBuilder.Entity<Doctor>().ToTable("Doctors");
            modelBuilder.Entity<Doctor>().HasKey(e => e.DoctorID);
            modelBuilder.Entity<Doctor>().Property(d => d.ProfileCompletionPercent).HasPrecision(5,2);
            modelBuilder.Entity<Doctor>()
                 .HasMany(d => d.DoctorDepartments)
                 .WithOne(dd => dd.Doctor)
                 .HasForeignKey(dd => dd.DoctorID);
           modelBuilder.Entity<Doctor>()
                 .HasMany(d => d.DoctorSpecializations)
                 .WithOne(ds => ds.Doctor)
                 .HasForeignKey(ds => ds.DoctorID);
            modelBuilder.Entity<DoctorDepartment>().ToTable("DoctorDepartments");
            modelBuilder.Entity<DoctorDepartment>().HasKey(e => e.DoctorDepartmentID);
            modelBuilder.Entity<DoctorDepartment>()
                 .HasOne(dd => dd.Department)
                 .WithMany(d => d.DoctorDepartments)
                 .HasForeignKey(dd => dd.DepartmentID);
            modelBuilder.Entity<DoctorDepartment>().Property(dd => dd.HospitalId).IsRequired(false);
            modelBuilder.Entity<DoctorSpecialization>().ToTable("DoctorSpecializations");
            modelBuilder.Entity<DoctorSpecialization>().HasKey(e => e.DoctorSpecializationID);
            modelBuilder.Entity<DoctorSpecialization>()
                 .HasOne(ds => ds.Specialization)
                 .WithMany(s => s.DoctorSpecializations)
                 .HasForeignKey(ds => ds.SpecializationID);
            modelBuilder.Entity<DoctorSpecialization>().Property(ds => ds.HospitalId).IsRequired(false);
            // dbo.DoctorReviews.Rating is TINYINT (create_doctor_review_table.sql) but the CLR
            // property is `int`, and with no explicit column-type mapping EF's default convention
            // assumes the column is INT — fine for aggregates (SQL Server's AVG/whatever already
            // promotes TINYINT to int on the wire), but a plain SELECT of the raw column throws
            // "Unable to cast object of type 'System.Byte' to type 'System.Int32'" the moment a row
            // actually exists to read, since SqlDataReader is strictly typed per the real wire type.
            modelBuilder.Entity<DoctorReview>().Property(r => r.Rating).HasColumnType("tinyint");
            modelBuilder.Entity<PrescriptionHeaderFooter>().ToTable("PrescriptionHeaderFooter");
            modelBuilder.Entity<UserInvitation>().ToTable("UserInvitations");
            modelBuilder.Entity<DoctorShiftTemplate>().ToTable("DoctorShiftTemplates");
            modelBuilder.Entity<DoctorShiftOverride>().ToTable("DoctorShiftOverrides");
            modelBuilder.Entity<DoctorTimeOff>().ToTable("DoctorTimeOffs");
            modelBuilder.Entity<UserProfile>(entity =>
            {

                entity.Property(u => u.ProfileCompletionPercentage)
                      .HasColumnName("ProfileCompletionPercent")
                      .HasDefaultValue(0);
            });

            modelBuilder.Entity<User>().HasKey(e => e.UserID);
            modelBuilder.Entity<User>().Property(u => u.UserStatusId).IsRequired();
            modelBuilder.Entity<User>()
                 .HasOne(u => u.UserStatus)
                 .WithMany()
                 .HasForeignKey(u => u.UserStatusId);

            modelBuilder.Entity<UserAuth>().HasKey(e => e.UserAuthID);
            modelBuilder.Entity<UserAuth>().Property(ua => ua.UserStatusId).IsRequired();
            modelBuilder.Entity<UserAuth>()
                 .HasOne(ua => ua.UserStatus)
                 .WithMany()
                 .HasForeignKey(ua => ua.UserStatusId);

            modelBuilder.Entity<UserProfile>().HasKey(e => e.UserProfileID);
            modelBuilder.Entity<UserProfile>().Property(up => up.UserStatusId).IsRequired();
            modelBuilder.Entity<UserProfile>()
                 .HasOne(up => up.UserStatus)
                 .WithMany()
                 .HasForeignKey(up => up.UserStatusId);

            modelBuilder.Entity<Role>().HasKey(e => e.RoleID);
            modelBuilder.Entity<RolePermission>().HasKey(e => new { e.RoleID, e.PermissionKey });
            modelBuilder.Entity<UserRole>().HasKey(e => new { e.UserID, e.RoleID });

            modelBuilder.Entity<PlatformSetting>().HasKey(e => e.SettingKey);
            modelBuilder.Entity<HospitalFreeTierLimit>().HasKey(e => e.HospitalId);
            modelBuilder.Entity<HospitalMonthlyUsage>().HasKey(e => new { e.HospitalId, e.YearMonth });

            modelBuilder.Entity<Hospital>().HasKey(e => e.HospitalID);
            modelBuilder.Entity<HospitalUser>().HasKey(e => e.HospitalUserID);
            modelBuilder.Entity<HospitalProfileStatus>().HasKey(e => e.HospitalID);
            modelBuilder.Entity<HospitalSetting>().HasKey(e => e.HospitalID);

            modelBuilder.Entity<Department>().HasKey(e => e.DepartmentID);
            modelBuilder.Entity<HospitalDepartmentMapping>().HasKey(e => e.MappingID);
            modelBuilder.Entity<Specialization>().HasKey(e => e.SpecializationID);


            modelBuilder.Entity<PrescriptionHeaderFooter>().HasKey(e => e.PrescriptionTemplateID);
            modelBuilder.Entity<DoctorShiftTemplate>().HasKey(e => e.TemplateID);
            modelBuilder.Entity<DoctorShiftOverride>().HasKey(e => e.OverrideID);
            modelBuilder.Entity<DoctorTimeOff>().HasKey(e => e.TimeOffID);
            modelBuilder.Entity<PrescriptionSetting>().HasKey(e => e.PrescriptionSettingId);
            modelBuilder.Entity<DischargeSetting>().HasKey(e => e.DischargeSettingId);
            modelBuilder.Entity<DischargeTemplate>(entity =>
            {
                entity.ToTable("DischargeTemplate");
                entity.HasKey(e => e.DischargeTemplateId);
            });

            // Configure PrescriptionAttachment
            modelBuilder.Entity<PrescriptionAttachment>().ToTable("PrescriptionAttachment");
            modelBuilder.Entity<PrescriptionAttachment>().HasKey(e => e.AttachmentId);
            modelBuilder.Entity<PrescriptionAttachment>().Property(e => e.UploadedAt).HasColumnType("datetime2").IsRequired(false);
            modelBuilder.Entity<PrescriptionAttachment>().Property(e => e.RowVersion).IsRowVersion();

            // Configure PrescriptionDrawing
            modelBuilder.Entity<PrescriptionDrawing>().ToTable("PrescriptionDrawing");
            modelBuilder.Entity<PrescriptionDrawing>().HasKey(e => e.DrawingId);
            modelBuilder.Entity<PrescriptionDrawing>().Property(e => e.UploadedAt).HasColumnType("datetime2").IsRequired(false);
            modelBuilder.Entity<PrescriptionDrawing>().Property(e => e.RowVersion).IsRowVersion();

            // Configure OTPlan
            modelBuilder.Entity<OTPlan>().ToTable("OTPlan");
            modelBuilder.Entity<OTPlan>().HasKey(e => e.OtPlanId);
            modelBuilder.Entity<OTPlan>().Property(e => e.CreatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<OTPlan>().Property(e => e.UpdatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<OTPlan>().Property(e => e.RowVersion).IsRowVersion();

            // Configure PackageType
            modelBuilder.Entity<PackageType>().ToTable("PackageType");
            modelBuilder.Entity<PackageType>().HasKey(e => e.PackageTypeId);
            modelBuilder.Entity<PackageType>().Property(e => e.CreatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<PackageType>().Property(e => e.UpdatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<PackageType>().Property(e => e.RowVersion).IsRowVersion();

            // Configure OrderSet
            modelBuilder.Entity<OrderSet>().ToTable("OrderSet");
            modelBuilder.Entity<OrderSet>().HasKey(e => e.OrderSetId);
            modelBuilder.Entity<OrderSet>().Property(e => e.CreatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<OrderSet>().Property(e => e.UpdatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<OrderSet>().Property(e => e.RowVersion).IsRowVersion();

            // Configure OTPlanPackageType (many-to-many join: an OT Plan may offer several Package Types)
            modelBuilder.Entity<OTPlanPackageType>().ToTable("OTPlanPackageType");
            modelBuilder.Entity<OTPlanPackageType>().HasKey(e => new { e.OtPlanId, e.PackageTypeId });
            modelBuilder.Entity<OTPlanPackageType>().Property(e => e.CreatedAt).HasColumnType("datetime2");

            // Configure AdmissionReferral
            modelBuilder.Entity<AdmissionReferral>().ToTable("AdmissionReferral");
            modelBuilder.Entity<AdmissionReferral>().HasKey(e => e.ReferralId);
            modelBuilder.Entity<AdmissionReferral>().Property(e => e.CreatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<AdmissionReferral>().Property(e => e.UpdatedAt).HasColumnType("datetime2");
            modelBuilder.Entity<AdmissionReferral>().Property(e => e.RowVersion).IsRowVersion();

            // Configure AdmissionReferralStatusHistory
            modelBuilder.Entity<AdmissionReferralStatusHistory>().ToTable("AdmissionReferralStatusHistory");
            modelBuilder.Entity<AdmissionReferralStatusHistory>().HasKey(e => e.HistoryId);
            modelBuilder.Entity<AdmissionReferralStatusHistory>().Property(e => e.ChangedAt).HasColumnType("datetime2");

            // Configure AdmissionReferralComment
            modelBuilder.Entity<AdmissionReferralComment>().ToTable("AdmissionReferralComment");
            modelBuilder.Entity<AdmissionReferralComment>().HasKey(e => e.CommentId);
            modelBuilder.Entity<AdmissionReferralComment>().Property(e => e.CreatedAt).HasColumnType("datetime2(3)");

            modelBuilder.Entity<UserAuth>()
                .HasOne(ua => ua.User)
                .WithMany(u => u.UserAuths)
                .HasForeignKey(ua => ua.UserID);

            modelBuilder.Entity<UserProfile>()
                .HasOne(up => up.User)
                .WithMany(u => u.UserProfiles)
                .HasForeignKey(up => up.UserID);

            modelBuilder.Entity<RolePermission>()
                .HasOne(rp => rp.Role)
                .WithMany(r => r.RolePermissions)
                .HasForeignKey(rp => rp.RoleID);

            modelBuilder.Entity<UserRole>()
                .HasOne(ur => ur.User)
                .WithMany(u => u.UserRoles)
                .HasForeignKey(ur => ur.UserID);

            modelBuilder.Entity<UserRole>()
                .HasOne(ur => ur.Role)
                .WithMany(r => r.UserRoles)
                .HasForeignKey(ur => ur.RoleID);


            modelBuilder.Entity<Hospital>()
                .HasOne(h => h.CreatedByUser)
                .WithMany(u => u.CreatedHospitals)
                .HasForeignKey(h => h.CreatedByUserID);

            modelBuilder.Entity<HospitalChain>().HasKey(c => c.ChainId);
            modelBuilder.Entity<Hospital>()
                .HasOne(h => h.Chain)
                .WithMany(c => c.Hospitals)
                .HasForeignKey(h => h.ChainId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<HospitalUser>()
                .HasOne(hu => hu.Hospital)
                .WithMany(h => h.HospitalUsers)
                .HasForeignKey(hu => hu.HospitalID);

            modelBuilder.Entity<HospitalUser>()
                .HasOne(hu => hu.User)
                .WithMany(u => u.HospitalUsers)
                .HasForeignKey(hu => hu.UserID);

            modelBuilder.Entity<HospitalProfileStatus>()
                .HasOne(hps => hps.Hospital)
                .WithOne(h => h.HospitalProfileStatus)
                .HasForeignKey<HospitalProfileStatus>(hps => hps.HospitalID);

            modelBuilder.Entity<HospitalSetting>()
                .HasOne(hs => hs.Hospital)
                .WithOne(h => h.HospitalSetting)
                .HasForeignKey<HospitalSetting>(hs => hs.HospitalID);


            modelBuilder.Entity<Department>()
                .HasOne(d => d.CreatedByUser)
                .WithMany(u => u.CreatedDepartments)
                .HasForeignKey(d => d.CreatedByUserID);

            modelBuilder.Entity<HospitalDepartmentMapping>()
                .HasOne(hdm => hdm.Hospital)
                .WithMany(h => h.HospitalDepartmentMappings)
                .HasForeignKey(hdm => hdm.HospitalID);

            modelBuilder.Entity<HospitalDepartmentMapping>()
                .HasOne(hdm => hdm.Department)
                .WithMany(d => d.HospitalDepartmentMappings)
                .HasForeignKey(hdm => hdm.DepartmentID);


            modelBuilder.Entity<Specialization>()
                .HasOne(s => s.CreatedByUser)
                .WithMany(u => u.CreatedSpecializations)
                .HasForeignKey(s => s.CreatedByUserID);


            modelBuilder.Entity<Doctor>()
                .HasOne(d => d.User)
                .WithMany(u => u.Doctors)
                .HasForeignKey(d => d.UserID);

            modelBuilder.Entity<Doctor>()
                .HasOne(d => d.PrimaryDepartment)
                .WithMany()
                .HasForeignKey(d => d.PrimaryDepartmentID);

            modelBuilder.Entity<DoctorDepartment>()
                .HasOne(dd => dd.Doctor)
                .WithMany(d => d.DoctorDepartments)
                .HasForeignKey(dd => dd.DoctorID);

            modelBuilder.Entity<DoctorDepartment>()
                .HasOne(dd => dd.Department)
                .WithMany(d => d.DoctorDepartments)
                .HasForeignKey(dd => dd.DepartmentID);

            modelBuilder.Entity<DoctorSpecialization>()
                .HasOne(ds => ds.Doctor)
                .WithMany(d => d.DoctorSpecializations)
                .HasForeignKey(ds => ds.DoctorID);

            modelBuilder.Entity<DoctorSpecialization>()
                .HasOne(ds => ds.Specialization)
                .WithMany(s => s.DoctorSpecializations)
                .HasForeignKey(ds => ds.SpecializationID);

            modelBuilder.Entity<UserInvitation>(entity =>
            {
                entity.Property(ui => ui.RecipientName).HasMaxLength(150);
                entity.Property(ui => ui.RecipientMobile).HasMaxLength(20).IsRequired();
                entity.Property(ui => ui.RecipientEmail).HasMaxLength(150);
                entity.Property(ui => ui.TokenHash).HasColumnType("varbinary(64)").IsRequired();
                entity.Property(ui => ui.Status).HasMaxLength(20).IsRequired();

                entity.HasOne(ui => ui.Hospital)
                      .WithMany(h => h.UserInvitations)
                      .HasForeignKey(ui => ui.HospitalID);

                entity.HasOne(ui => ui.Role)
                      .WithMany(r => r.UserInvitations)
                      .HasForeignKey(ui => ui.RoleID);

                entity.HasOne(ui => ui.InvitedByUser)
                      .WithMany(u => u.SentUserInvitations)
                      .HasForeignKey(ui => ui.InvitedByUserID);
            });

            // Remove invalid property configurations for FooterNote and HeaderNote
            modelBuilder.Entity<PrescriptionHeaderFooter>(entity =>
            {
                entity.Property(phf => phf.HospitalID).IsRequired();
            });

            modelBuilder.Entity<DoctorShiftOverride>(entity =>
            {
                entity.HasOne(dso => dso.Doctor)
                      .WithMany(d => d.DoctorShiftOverrides)
                      .HasForeignKey(dso => dso.DoctorID);

                entity.Property(dso => dso.OverrideDate).HasColumnType("date");
                entity.Property(dso => dso.StartDate).HasColumnType("date");
                entity.Property(dso => dso.EndDate).HasColumnType("date");
            });

            modelBuilder.Entity<DoctorTimeOff>(entity =>
            {
                entity.HasOne(dto => dto.Doctor)
                      .WithMany(d => d.DoctorTimeOffs)
                      .HasForeignKey(dto => dto.DoctorID);

                entity.Property(dto => dto.FromDate).HasColumnType("date");
                entity.Property(dto => dto.ToDate).HasColumnType("date");
            });

            // Configure DoctorQueue composite key
            modelBuilder.Entity<DoctorQueue>().ToTable("DoctorQueues");
            modelBuilder.Entity<DoctorQueue>().HasKey(dq => new { dq.HospitalId, dq.DoctorId, dq.TokenDate });

            // Configure PathologyTokenQueue composite key
            modelBuilder.Entity<PathologyTokenQueue>().ToTable("PathologyTokenQueue");
            modelBuilder.Entity<PathologyTokenQueue>().HasKey(q => new { q.HospitalId, q.TokenDate });

            // DoctorPreferredMedicine
            modelBuilder.Entity<DoctorPreferredMedicine>().ToTable("DoctorPreferredMedicine");
            modelBuilder.Entity<DoctorPreferredMedicine>().HasKey(e => e.PreferrredId);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.MedicineName).HasMaxLength(400);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.BrandName).HasMaxLength(400);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.GenericName).HasMaxLength(400).IsRequired();
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.Manufacturer).HasMaxLength(200);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.DosageForm).HasMaxLength(100);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.Strength).HasMaxLength(100);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.Price);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.Usage).HasMaxLength(500);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.SideEffects).HasMaxLength(500);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.Notes).HasMaxLength(1000);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.IsActive).IsRequired();
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.CreatedAt).HasColumnType("datetime2").IsRequired();
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.CreatedBy).HasMaxLength(100).IsRequired(false);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.UpdatedAt).HasColumnType("datetime2").IsRequired(false);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.UpdatedBy).HasMaxLength(100).IsRequired(false);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.UsageCount);
            modelBuilder.Entity<DoctorPreferredMedicine>().Property(e => e.RowVersion).IsRowVersion();

            modelBuilder.Entity<UserStatus>().ToTable("UserStatus");
            modelBuilder.Entity<UserStatus>().HasKey(us => us.UserStatusId);
            modelBuilder.Entity<UserStatus>().Property(us => us.StatusName).HasMaxLength(50).IsRequired();

            modelBuilder.Entity<UserHistory>().ToTable("UserHistory");
            modelBuilder.Entity<UserHistory>().HasKey(uh => new { uh.UserId, uh.UpdatedDate });
            modelBuilder.Entity<UserHistory>().Property(uh => uh.UserStatusId).IsRequired();
            modelBuilder.Entity<UserHistory>().Property(uh => uh.UpdatedBy).IsRequired();
            modelBuilder.Entity<UserHistory>().Property(uh => uh.UpdatedDate).HasColumnType("datetime2(3)").IsRequired();
            modelBuilder.Entity<UserHistory>()
                .HasOne(uh => uh.UserStatus)
                .WithMany(us => us.UserHistories)
                .HasForeignKey(uh => uh.UserStatusId);

            modelBuilder.Entity<Referrer>(entity =>
            {
                entity.ToTable("Referrer");
                entity.HasKey(r => r.ReferrerId);
                entity.Property(r => r.ReferrerName).HasMaxLength(200).IsRequired();
                entity.Property(r => r.ReferrerType).HasMaxLength(20).IsRequired();
                entity.Property(r => r.Phone).HasMaxLength(20);
                entity.Property(r => r.Email).HasMaxLength(120);
                entity.Property(r => r.Address).HasMaxLength(500);
                entity.Property(r => r.Pan).HasMaxLength(10);
                entity.Property(r => r.DefaultRatePercent).HasPrecision(5, 2);
                entity.Property(r => r.Notes).HasMaxLength(300);
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<NumberSeries>(entity =>
            {
                entity.ToTable("NumberSeries");
                entity.HasKey(n => n.SeriesId);
                entity.Property(n => n.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<ChargeMaster>(entity =>
            {
                entity.ToTable("ChargeMaster");
                entity.HasKey(c => c.ChargeId);
                entity.Property(c => c.DefaultRate).HasPrecision(18, 2);
                entity.Property(c => c.DefaultQty).HasPrecision(10, 2);
                entity.Property(c => c.MaxDiscountPercent).HasPrecision(5, 2);
                entity.Property(c => c.IncentiveAmount).HasPrecision(18, 2);
                entity.Property(c => c.GstSlabPercent).HasPrecision(5, 2);
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<BedMaster>(entity =>
            {
                entity.ToTable("BedMaster");
                entity.HasKey(b => b.BedId);
                entity.Property(b => b.WardRoomDailyRate).HasPrecision(18, 2);
                entity.Property(b => b.BedDailyRateOverride).HasPrecision(18, 2);
                entity.Property(b => b.IncentiveAmount).HasPrecision(18, 2);
                entity.Property(b => b.LastStatusAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Room>(entity =>
            {
                entity.ToTable("Room");
                entity.HasKey(r => r.RoomId);
                entity.Property(r => r.DailyRate).HasPrecision(18, 2);
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Encounter>(entity =>
            {
                entity.ToTable("Encounter");
                entity.HasKey(e => e.EncounterId);
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Alert>(entity =>
            {
                entity.ToTable("Alert");
                entity.HasKey(a => a.AlertId);
                entity.Property(a => a.RaisedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.DispatchedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.AcknowledgedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.DismissedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.SnoozedUntil).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Admission>(entity =>
            {
                entity.ToTable("Admission");
                entity.HasKey(a => a.AdmissionId);
                entity.Property(a => a.DepositExpected).HasPrecision(18, 2);
                entity.Property(a => a.AdmittedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.ExpectedDischargeAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.DischargedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CancelledAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<AdmissionCoverage>(entity =>
            {
                entity.ToTable("AdmissionCoverage");
                entity.HasKey(c => c.CoverageId);
                entity.Property(c => c.SanctionedAmount).HasPrecision(18, 2);
                entity.Property(c => c.ValidFrom).HasColumnType("datetime2(3)");
                entity.Property(c => c.ValidTo).HasColumnType("datetime2(3)");
                entity.Property(c => c.ClaimSubmittedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.InsurerApprovalAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.EnhancementRequestedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.EnhancedSanctionedAmount).HasPrecision(18, 2);
                entity.Property(c => c.EnhancementApprovedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<DischargeSummary>(entity =>
            {
                entity.ToTable("DischargeSummary");
                entity.HasKey(d => d.DischargeSummaryId);
                entity.Property(d => d.FollowUpDate).HasColumnType("datetime2(3)");
                entity.Property(d => d.SignedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<DischargeMedication>(entity =>
            {
                entity.ToTable("DischargeMedication");
                entity.HasKey(d => d.DischargeMedicationId);
                entity.Property(d => d.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HospitalLinkKey>(entity =>
            {
                entity.ToTable("HospitalLinkKey");
                entity.HasKey(k => k.KeyId);
                entity.Property(k => k.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(k => k.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(k => k.PausedAt).HasColumnType("datetime2(3)");
                entity.Property(k => k.RevokedAt).HasColumnType("datetime2(3)");
                entity.Property(k => k.LastUsedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HospitalLinkCall>(entity =>
            {
                entity.ToTable("HospitalLinkCall");
                entity.HasKey(c => c.CallId);
                entity.Property(c => c.At).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<PublicApiClient>(entity =>
            {
                entity.ToTable("PublicApiClient");
                entity.HasKey(p => p.ApiClientId);
                entity.Property(p => p.LastUsedAt).HasColumnType("datetime2(3)");
                entity.Property(p => p.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(p => p.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticle>(entity =>
            {
                entity.ToTable("HealthArticle");
                entity.HasKey(a => a.ArticleId);
                entity.HasIndex(a => a.Slug).IsUnique();
                entity.Property(a => a.PublishedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.SubmittedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.ApprovedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthWikiContributor>(entity =>
            {
                entity.ToTable("HealthWikiContributor");
                entity.HasKey(c => c.ContributorId);
                entity.Property(c => c.ConsentAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.VerifiedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.LinkSentAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleRevision>(entity =>
            {
                entity.ToTable("HealthArticleRevision");
                entity.HasKey(r => r.RevisionId);
                entity.Ignore(r => r.IsOpen);
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.ResolvedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthWikiAudit>(entity =>
            {
                entity.ToTable("HealthWikiAudit");
                entity.HasKey(a => a.AuditId);
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleReview>(entity =>
            {
                entity.ToTable("HealthArticleReview");
                entity.HasKey(r => r.ReviewId);
                entity.Property(r => r.DecidedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleImage>(entity =>
            {
                entity.ToTable("HealthArticleImage");
                entity.HasKey(i => i.ImageId);
                entity.Property(i => i.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthWikiNotification>(entity =>
            {
                entity.ToTable("HealthWikiNotification");
                entity.HasKey(n => n.NotificationId);
                entity.Property(n => n.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.DeliveryAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticle>().Property(a => a.ScheduledFor).HasColumnType("datetime2(0)");
            modelBuilder.Entity<HealthArticle>().Property(a => a.FollowersNotifiedAt).HasColumnType("datetime2(0)");

            modelBuilder.Entity<HealthArticleComment>(entity =>
            {
                entity.ToTable("HealthArticleComment");
                entity.HasKey(c => c.CommentId);
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.ResolvedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleReaderComment>(entity =>
            {
                entity.ToTable("HealthArticleReaderComment");
                entity.HasKey(c => c.CommentId);
                entity.Property(c => c.AuthorName).HasMaxLength(60);
                entity.Property(c => c.Body).HasMaxLength(1000);
                entity.Property(c => c.VisitorKeyHash).HasMaxLength(64).IsUnicode(false).IsFixedLength();
                entity.Property(c => c.Status).HasMaxLength(10).IsUnicode(false);
                entity.Property(c => c.AllowedBy).HasMaxLength(120);
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.AllowedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.TakenDownAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.AuthorToldAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.TakenDownBy).HasMaxLength(120);
                entity.Property(c => c.TakenDownReason).HasMaxLength(300);
            });

            modelBuilder.Entity<HealthArticleReaderCommentReport>(entity =>
            {
                entity.ToTable("HealthArticleReaderCommentReport");
                entity.HasKey(r => new { r.CommentId, r.VisitorKeyHash });
                entity.Property(r => r.VisitorKeyHash).HasMaxLength(64).IsUnicode(false).IsFixedLength();
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleTranslation>(entity =>
            {
                entity.ToTable("HealthArticleTranslation");
                entity.HasKey(t => new { t.ArticleId, t.Lang });
                entity.Property(t => t.Lang).HasMaxLength(5).IsUnicode(false);
                entity.Property(t => t.Title).HasMaxLength(300);
                entity.Property(t => t.Description).HasMaxLength(1000);
                entity.Property(t => t.Status).HasMaxLength(12).IsUnicode(false);
                entity.Property(t => t.ReviewerNote).HasMaxLength(1000);
                entity.Property(t => t.LiveTitle).HasMaxLength(300);
                entity.Property(t => t.LiveDescription).HasMaxLength(1000);
                entity.Property(t => t.LiveSourceHash).HasMaxLength(64).IsUnicode(false).IsFixedLength();
                entity.Property(t => t.ApprovedByName).HasMaxLength(200);
                foreach (var p in new[] { nameof(HealthArticleTranslation.MachineDraftedAt), nameof(HealthArticleTranslation.SubmittedAt), nameof(HealthArticleTranslation.UpdatedAt), nameof(HealthArticleTranslation.PublishedAt), nameof(HealthArticleTranslation.ReviewerToldAt) })
                    entity.Property(p).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthWikiFollower>(entity =>
            {
                entity.ToTable("HealthWikiFollower");
                entity.HasKey(f => f.FollowerId);
                entity.HasIndex(f => new { f.ContributorId, f.Email }).IsUnique();
                entity.Property(f => f.Email).HasMaxLength(254);
                entity.Property(f => f.Status).HasMaxLength(12).IsUnicode(false);
                entity.Property(f => f.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(f => f.ConfirmedAt).HasColumnType("datetime2(3)");
                entity.Property(f => f.LastAskedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleCoAuthor>(entity =>
            {
                entity.ToTable("HealthArticleCoAuthor");
                entity.HasKey(c => new { c.ArticleId, c.ContributorId });
                entity.Property(c => c.InvitedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.RespondedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleLike>(entity =>
            {
                entity.ToTable("HealthArticleLike");
                entity.HasKey(l => new { l.ArticleId, l.VisitorKeyHash });
                entity.Property(l => l.VisitorKeyHash).HasColumnType("char(64)");
                entity.Property(l => l.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthArticleStatDaily>(entity =>
            {
                entity.ToTable("HealthArticleStatDaily");
                entity.HasKey(d => new { d.ArticleId, d.StatDate });
                entity.Property(d => d.StatDate).HasColumnType("date");
            });

            modelBuilder.Entity<HealthArticleAccessLink>(entity =>
            {
                entity.ToTable("HealthArticleAccessLink");
                entity.HasKey(l => l.LinkId);
                entity.HasIndex(l => l.TokenHash).IsUnique();
                entity.Property(l => l.TokenHash).HasColumnType("char(64)");
                entity.Property(l => l.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(l => l.UsedAt).HasColumnType("datetime2(3)");
                entity.Property(l => l.RevokedAt).HasColumnType("datetime2(3)");
                entity.Property(l => l.LastSentAt).HasColumnType("datetime2(3)");
                entity.Property(l => l.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<ContributorOtp>(entity =>
            {
                entity.ToTable("ContributorOtp");
                entity.HasKey(o => o.OtpId);
                entity.Property(o => o.CodeHash).HasColumnType("char(64)");
                entity.Property(o => o.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(o => o.ConsumedAt).HasColumnType("datetime2(3)");
                entity.Property(o => o.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<ContributorHandoff>(entity =>
            {
                entity.ToTable("ContributorHandoff");
                entity.HasKey(h => h.HandoffId);
                entity.Property(h => h.TokenHash).HasColumnType("char(64)");
                entity.Property(h => h.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(h => h.UsedAt).HasColumnType("datetime2(3)");
                entity.Property(h => h.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<ContributorSession>(entity =>
            {
                entity.ToTable("ContributorSession");
                entity.HasKey(s => s.SessionId);
                entity.HasIndex(s => s.TokenHash).IsUnique();
                entity.Property(s => s.TokenHash).HasColumnType("char(64)");
                entity.Property(s => s.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.LastSeenAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.RevokedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<HealthWikiTopicRequest>(entity =>
            {
                entity.ToTable("HealthWikiTopicRequest");
                entity.HasKey(t => t.TopicId);
                entity.Property(t => t.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.UpdatedAt).HasColumnType("datetime2(3)");
            });

            ConfigureUnclaimed(modelBuilder);

            modelBuilder.Entity<AdmissionStatusHistory>(entity =>
            {
                entity.ToTable("AdmissionStatusHistory");
                entity.HasKey(h => h.HistoryId);
                entity.Property(h => h.ChangedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<BedAssignment>(entity =>
            {
                entity.ToTable("BedAssignment");
                entity.HasKey(a => a.AssignmentId);
                entity.Property(a => a.DailyRateSnapshot).HasPrecision(18, 2);
                entity.Property(a => a.AssignedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.ReleasedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<AdmissionDoctorAssignment>(entity =>
            {
                entity.ToTable("AdmissionDoctorAssignment");
                entity.HasKey(a => a.AssignmentId);
                entity.Property(a => a.AssignedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UnassignedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<NurseShiftAssignment>(entity =>
            {
                entity.ToTable("NurseShiftAssignment");
                entity.HasKey(a => a.NurseShiftAssignmentId);
                entity.Property(a => a.ShiftDate).HasColumnType("date");
                entity.Property(a => a.AssignedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UnassignedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PatientNurseAssignment>(entity =>
            {
                entity.ToTable("PatientNurseAssignment");
                entity.HasKey(a => a.PatientNurseAssignmentId);
                entity.Property(a => a.ShiftDate).HasColumnType("date");
                entity.Property(a => a.AssignedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UnassignedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<AdmissionDocument>(entity =>
            {
                entity.ToTable("AdmissionDocument");
                entity.HasKey(d => d.DocumentId);
                entity.Property(d => d.UploadedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<ClinicalOrder>(entity =>
            {
                entity.ToTable("ClinicalOrder");
                entity.HasKey(o => o.OrderId);
                entity.Property(o => o.OrderedAt).HasColumnType("datetime2(3)");
                entity.Property(o => o.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(o => o.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(o => o.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<ClinicalOrderLine>(entity =>
            {
                entity.ToTable("ClinicalOrderLine");
                entity.HasKey(l => l.OrderLineId);
                entity.Property(l => l.Qty).HasPrecision(10, 2);
                entity.Property(l => l.ScheduledAt).HasColumnType("datetime2(3)");
                entity.Property(l => l.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(l => l.UpdatedAt).HasColumnType("datetime2(3)");
            });

            // RowVersion is a SQL Server `rowversion` column (DB-generated, cannot be inserted
            // explicitly) on all 7 Pathology tables -- without IsRowVersion(), EF sends an explicit
            // NULL for it on insert and every save fails. Never caught before now because no
            // controller exposed this pipeline over HTTP until the 1Lab Suite work.
            modelBuilder.Entity<LabConfiguration>(entity =>
            {
                entity.Property(c => c.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PathologyTestMaster>(entity =>
            {
                entity.Property(t => t.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PathologyReportTemplate>(entity =>
            {
                entity.Property(t => t.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PathologyOrder>(entity =>
            {
                entity.Property(o => o.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PathologyOrderLine>(entity =>
            {
                entity.Property(l => l.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PathologyResult>(entity =>
            {
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PathologyReport>(entity =>
            {
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<MedicationAdministration>(entity =>
            {
                entity.ToTable("MedicationAdministration");
                entity.HasKey(m => m.MedicationAdministrationId);
                entity.Property(m => m.ScheduledFor).HasColumnType("datetime2(3)");
                entity.Property(m => m.ActedAt).HasColumnType("datetime2(3)");
                entity.Property(m => m.WitnessConfirmedAt).HasColumnType("datetime2(3)");
                entity.Property(m => m.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(m => m.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<ConsentRecord>(entity =>
            {
                entity.ToTable("ConsentRecord");
                entity.HasKey(c => c.ConsentRecordId);
                entity.Property(c => c.SignedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<ConsentTemplate>(entity =>
            {
                entity.ToTable("ConsentTemplate");
                entity.HasKey(c => c.ConsentTemplateId);
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbhaAccount>(entity =>
            {
                entity.ToTable("AbhaAccount");
                entity.HasKey(a => a.AbhaAccountId);
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmProfileShare>(entity =>
            {
                entity.ToTable("AbdmProfileShare");
                entity.HasKey(s => s.ProfileShareId);
                entity.Property(s => s.ReceivedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.HandledAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.TokenExpiresAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<NhcxLedgerEntry>(entity =>
            {
                entity.ToTable("NhcxLedger");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).HasColumnType("char(8)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetimeoffset(3)");
                entity.Property(e => e.Day).HasColumnType("date");
                entity.HasIndex(e => new { e.Direction, e.ApiCallId });
                entity.HasIndex(e => e.CorrelationId);
                entity.HasIndex(e => e.Day);
            });

            modelBuilder.Entity<NhcxFacility>(entity =>
            {
                entity.ToTable("NhcxFacility");
                entity.HasKey(e => e.HospitalId);
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)");
            });
            modelBuilder.Entity<NhcxCounter>(entity => { entity.ToTable("NhcxCounter"); entity.HasKey(e => e.Name); });
            modelBuilder.Entity<NhcxParticipant>(entity =>
            {
                entity.ToTable("NhcxParticipant");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.Code).IsUnique();
                entity.HasIndex(e => new { e.Role, e.EntityType });
                entity.HasIndex(e => new { e.Role, e.Name });
            });
            modelBuilder.Entity<NhcxPayerConfig>(entity =>
            {
                entity.ToTable("NhcxPayerConfig");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.HospitalId, e.PayerCode }).IsUnique().HasFilter("[PayerCode] IS NOT NULL");
                entity.HasIndex(e => new { e.HospitalId, e.Base }).IsUnique().HasFilter("[Kind] = 'default'");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)");
            });
            modelBuilder.Entity<NhcxClaim>(entity =>
            {
                entity.ToTable("NhcxClaim");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.ExternalId).IsUnique();
                entity.HasIndex(e => e.ClaimNo).IsUnique();
                entity.HasIndex(e => e.CorrelationId);
                entity.HasIndex(e => new { e.HospitalId, e.Provisional, e.Id });
                entity.Property(e => e.AllowedAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.UsedAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.PreauthTotal).HasColumnType("decimal(18,2)");
                entity.Property(e => e.PlanPeriodStart).HasColumnType("date");
                entity.Property(e => e.PlanPeriodEnd).HasColumnType("date");
                entity.Property(e => e.AdmissionDate).HasColumnType("date");
                entity.Property(e => e.ExpectedDischargeDate).HasColumnType("date");
            });
            modelBuilder.Entity<NhcxClaimPlan>(entity =>
            {
                entity.ToTable("NhcxClaimPlan");
                entity.HasIndex(e => e.ClaimId).IsUnique();
                entity.HasIndex(e => e.CorrelationId);
                entity.Property(e => e.SumInsured).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimAuth>(entity =>
            {
                entity.ToTable("NhcxClaimAuth");
                entity.HasIndex(e => e.ClaimId).IsUnique();
                entity.HasIndex(e => e.CorrelationId);
            });
            modelBuilder.Entity<NhcxClaimPlanBenefit>(entity =>
            {
                entity.ToTable("NhcxClaimPlanBenefit");
                entity.HasIndex(e => new { e.PlanId, e.Seq });
                entity.Property(e => e.Rate).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimPlanForm>(entity =>
            {
                entity.ToTable("NhcxClaimPlanForm");
                entity.HasIndex(e => new { e.PlanId, e.Url }).IsUnique();
            });
            modelBuilder.Entity<NhcxClaimAuthItem>(entity =>
            {
                entity.ToTable("NhcxClaimAuthItem");
                entity.HasIndex(e => new { e.AuthId, e.Seq });
                entity.Property(e => e.AllowedAmount).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimAuthRequirement>(entity =>
            {
                entity.ToTable("NhcxClaimAuthRequirement");
                entity.HasIndex(e => new { e.AuthId, e.Seq });
            });
            modelBuilder.Entity<NhcxClaimDiagnosis>(entity => { entity.ToTable("NhcxClaimDiagnosis"); entity.HasIndex(e => new { e.ClaimId, e.Seq }); });
            modelBuilder.Entity<NhcxClaimCareTeam>(entity => { entity.ToTable("NhcxClaimCareTeam"); entity.HasIndex(e => new { e.ClaimId, e.Seq }); });
            modelBuilder.Entity<NhcxClaimFormAnswer>(entity =>
            {
                entity.ToTable("NhcxClaimFormAnswer");
                entity.HasIndex(e => new { e.ClaimId, e.FormUrl, e.LinkId }).IsUnique();
            });
            modelBuilder.Entity<NhcxClaimPaymentDetail>(entity =>
            {
                entity.ToTable("NhcxClaimPaymentDetail");
                entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
                entity.HasIndex(e => new { e.PaymentId, e.Seq });
            });
            modelBuilder.Entity<NhcxBiometricAuth>(entity =>
            {
                entity.ToTable("NhcxBiometricAuth");
                entity.HasIndex(e => new { e.PatientId, e.PayerCode, e.Stage, e.CreatedAt });
                entity.HasIndex(e => new { e.ClaimId, e.Stage, e.CreatedAt });
            });
            modelBuilder.Entity<NhcxClaimDocument>(entity =>
            {
                entity.ToTable("NhcxClaimDocument");
                entity.HasIndex(e => new { e.ClaimId, e.Id });
                entity.HasIndex(e => e.SentCorrelationId);
            });
            modelBuilder.Entity<NhcxClaimLine>(entity =>
            {
                entity.ToTable("NhcxClaimLine");
                entity.HasIndex(e => new { e.ClaimId, e.Seq });
                foreach (var p in new[] { nameof(NhcxClaimLine.UnitPrice), nameof(NhcxClaimLine.Quantity), nameof(NhcxClaimLine.Amount) })
                    entity.Property(p).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimPreauth>(entity =>
            {
                entity.ToTable("NhcxClaimPreauth");
                entity.HasIndex(e => e.ClaimId).IsUnique();
                entity.HasIndex(e => e.CorrelationId);
                entity.HasIndex(e => e.CancelCorrelationId);
                foreach (var p in new[] { nameof(NhcxClaimPreauth.ApprovedAmount), nameof(NhcxClaimPreauth.EligibleAmount), nameof(NhcxClaimPreauth.SubmittedAmount), nameof(NhcxClaimPreauth.RequestedAmount) })
                    entity.Property(p).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimPredetermination>(entity =>
            {
                entity.ToTable("NhcxClaimPredetermination");
                entity.HasIndex(e => e.CorrelationId);
                entity.Property(e => e.AllowedAmount).HasColumnType("decimal(18,2)");
                entity.Property(e => e.RequestedAmount).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimSubmission>(entity =>
            {
                entity.ToTable("NhcxClaimSubmission");
                entity.HasIndex(e => e.ClaimId).IsUnique();
                entity.HasIndex(e => e.CorrelationId);
                entity.Property(e => e.DischargeDate).HasColumnType("datetime2(0)");
                entity.Property(e => e.SurgeryDate).HasColumnType("datetime2(0)");
                foreach (var p in new[] { nameof(NhcxClaimSubmission.ApprovedAmount), nameof(NhcxClaimSubmission.EligibleAmount), nameof(NhcxClaimSubmission.SubmittedAmount), nameof(NhcxClaimSubmission.RequestedAmount), nameof(NhcxClaimSubmission.DischargeApprovedAmount) })
                    entity.Property(p).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimPayment>(entity =>
            {
                entity.ToTable("NhcxClaimPayment");
                entity.HasIndex(e => e.ClaimId);
                entity.HasIndex(e => e.CorrelationId).IsUnique().HasFilter("[CorrelationId] IS NOT NULL");
                entity.HasIndex(e => e.AckCorrelationId);
                entity.Property(e => e.PaymentDate).HasColumnType("date");
                entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
            });
            modelBuilder.Entity<NhcxClaimQuery>(entity =>
            {
                entity.ToTable("NhcxClaimQuery");
                entity.HasIndex(e => e.ClaimId);
                entity.HasIndex(e => e.CorrelationId).IsUnique().HasFilter("[CorrelationId] IS NOT NULL");
                entity.HasIndex(e => e.ReplyCorrelationId);
            });
            modelBuilder.Entity<NhcxClaimAdjudication>(entity =>
            {
                entity.ToTable("NhcxClaimAdjudication");
                entity.HasIndex(e => e.ClaimId);
                entity.HasIndex(e => e.CorrelationId);
            });
            modelBuilder.Entity<NhcxClaimEnquiry>(entity =>
            {
                entity.ToTable("NhcxClaimEnquiry");
                entity.HasIndex(e => e.ClaimId);
                entity.HasIndex(e => e.CorrelationId);
                entity.Property(e => e.Amount).HasColumnType("decimal(18,2)");
            });

            modelBuilder.Entity<MagicLoginToken>(entity =>
            {
                entity.ToTable("MagicLoginToken");
                entity.HasKey(t => t.TokenId);
                entity.Property(t => t.TokenHash).HasColumnType("char(64)");
                entity.Property(t => t.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.ConsumedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<AbdmFacility>(entity =>
            {
                entity.ToTable("AbdmFacility");
                entity.HasKey(f => f.HospitalId);
                entity.Property(f => f.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmExchange>(entity =>
            {
                entity.ToTable("AbdmExchange");
                entity.HasKey(e => e.ExchangeId);
                entity.HasIndex(e => e.RequestId).IsUnique();
                entity.Property(e => e.SentAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.AcceptedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.AnsweredAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmInbound>(entity =>
            {
                entity.ToTable("AbdmInbound");
                entity.HasKey(i => i.InboundId);
                entity.Property(i => i.ReceivedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.ProcessedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmCareContext>(entity =>
            {
                entity.ToTable("AbdmCareContext");
                entity.HasKey(c => c.CareContextId);
                entity.HasIndex(c => new { c.HospitalId, c.SourceType, c.SourceId }).IsUnique();
                // The button and the token callback can both try to move the same row on; only
                // the one whose expected status still holds wins, so a link is never sent twice.
                entity.Property(c => c.LinkStatus).IsConcurrencyToken();
                entity.Property(c => c.LinkedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmLinkToken>(entity =>
            {
                entity.ToTable("AbdmLinkToken");
                entity.HasKey(t => t.LinkTokenId);
                entity.Property(t => t.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.ReceivedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmConsent>(entity =>
            {
                entity.ToTable("AbdmConsent");
                entity.HasKey(c => c.ConsentRowId);
                entity.HasIndex(c => new { c.HospitalId, c.Role, c.ConsentId }).IsUnique();
                entity.Property(c => c.DateFrom).HasColumnType("datetime2(3)");
                entity.Property(c => c.DateTo).HasColumnType("datetime2(3)");
                entity.Property(c => c.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmDataTransfer>(entity =>
            {
                entity.ToTable("AbdmDataTransfer");
                entity.HasKey(t => t.TransferId);
                entity.HasIndex(t => new { t.HospitalId, t.TransactionId });
                entity.Property(t => t.RequestedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.CompletedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmReceivedRecord>(entity =>
            {
                entity.ToTable("AbdmReceivedRecord");
                entity.HasKey(r => r.ReceivedRecordId);
                entity.HasIndex(r => new { r.HospitalId, r.PatientId });
                entity.Property(r => r.ReceivedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.EraseAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<AbdmLinkRequest>(entity =>
            {
                entity.ToTable("AbdmLinkRequest");
                entity.HasKey(r => r.LinkRequestId);
                entity.HasIndex(r => new { r.HospitalId, r.TransactionId });
                entity.HasIndex(r => r.LinkReferenceNumber);
                entity.Property(r => r.OtpExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<VitalReading>(entity =>
            {
                entity.ToTable("VitalReading");
                entity.HasKey(v => v.VitalReadingId);
                entity.Property(v => v.Temperature).HasPrecision(5, 2);
                entity.Property(v => v.SpO2).HasPrecision(5, 2);
                entity.Property(v => v.WeightKg).HasPrecision(6, 2);
                entity.Property(v => v.HeightCm).HasPrecision(6, 2);
                entity.Property(v => v.BMI).HasPrecision(5, 2);
                entity.Property(v => v.RecordedAt).HasColumnType("datetime2(3)");
                entity.Property(v => v.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(v => v.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(v => v.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<FluidEntry>(entity =>
            {
                entity.ToTable("FluidEntry");
                entity.HasKey(f => f.FluidEntryId);
                entity.Property(f => f.VolumeMl).HasPrecision(8, 2);
                entity.Property(f => f.RecordedAt).HasColumnType("datetime2(3)");
                entity.Property(f => f.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(f => f.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(f => f.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<GlucoseReading>(entity =>
            {
                entity.ToTable("GlucoseReading");
                entity.HasKey(g => g.GlucoseReadingId);
                entity.Property(g => g.Value).HasPrecision(6, 2);
                entity.Property(g => g.ValueMgDl).HasPrecision(6, 2);
                entity.Property(g => g.InsulinUnits).HasPrecision(5, 2);
                entity.Property(g => g.RecordedAt).HasColumnType("datetime2(3)");
                entity.Property(g => g.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(g => g.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(g => g.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<NursingAssessment>(entity =>
            {
                entity.ToTable("NursingAssessment");
                entity.HasKey(n => n.NursingAssessmentId);
                entity.Property(n => n.AssessedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<RoundNote>(entity =>
            {
                entity.ToTable("RoundNote");
                entity.HasKey(r => r.RoundNoteId);
                entity.Property(r => r.NotedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<ShiftHandoverNote>(entity =>
            {
                entity.ToTable("ShiftHandoverNote");
                entity.HasKey(s => s.ShiftHandoverNoteId);
                entity.Property(s => s.ShiftDate).HasColumnType("date");
                entity.Property(s => s.IncomingAckAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.HandoverAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<NursingCarePlanItem>(entity =>
            {
                entity.ToTable("NursingCarePlanItem");
                entity.HasKey(n => n.CarePlanItemId);
                entity.Property(n => n.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.ResolvedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(n => n.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<RestraintOrder>(entity =>
            {
                entity.ToTable("RestraintOrder");
                entity.HasKey(r => r.RestraintOrderId);
                entity.Property(r => r.OrderedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.StartedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.FamilyNotifiedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.ReleasedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PatientRegistration>(entity =>
            {
                entity.ToTable("PatientRegistrations");
                entity.HasKey(p => p.RegistrationId);
                // FullNameSoundex is a computed PERSISTED column in the DB (SOUNDEX(FullName)) —
                // see SearchPatientHandler for why this needs to be an indexed column, not an
                // inline SOUNDEX() call.
                entity.Property(p => p.FullNameSoundex)
                      .ValueGeneratedOnAddOrUpdate()
                      .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            });

            modelBuilder.Entity<BillingChargeEvent>(entity =>
            {
                entity.ToTable("BillingChargeEvent");
                entity.HasKey(e => e.ChargeEventId);
                // GrossAmount is a computed PERSISTED column in the DB.
                entity.Property(e => e.GrossAmount)
                      .ValueGeneratedOnAddOrUpdate()
                      .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
                entity.Property(e => e.DiscountAmount).HasPrecision(18, 2);
                entity.Property(e => e.NetAmount).HasPrecision(18, 2);
                entity.Property(e => e.IncentiveAmount).HasPrecision(18, 2);
                entity.Property(e => e.UnitPrice).HasPrecision(18, 2);
                entity.Property(e => e.Qty).HasPrecision(10, 2);
                entity.Property(e => e.HsnSacCode).HasMaxLength(10);
                entity.Property(e => e.GstRate).HasPrecision(5, 2);
                entity.Property(e => e.TaxableAmount).HasPrecision(18, 2);
                entity.Property(e => e.CgstAmount).HasPrecision(18, 2);
                entity.Property(e => e.SgstAmount).HasPrecision(18, 2);
                entity.Property(e => e.IgstAmount).HasPrecision(18, 2);
                entity.Property(e => e.TaxAmount).HasPrecision(18, 2);
                entity.Property(e => e.IdempotencyKey).HasMaxLength(100);
                entity.Property(e => e.ServiceDate).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<BillingInvoice>(entity =>
            {
                entity.ToTable("BillingInvoice");
                entity.HasKey(e => e.InvoiceId);
                entity.Property(e => e.GrossAmount).HasPrecision(18, 2);
                entity.Property(e => e.DiscountAmount).HasPrecision(18, 2);
                entity.Property(e => e.NetAmount).HasPrecision(18, 2);
                entity.Property(e => e.TaxableAmount).HasPrecision(18, 2);
                entity.Property(e => e.CgstAmount).HasPrecision(18, 2);
                entity.Property(e => e.SgstAmount).HasPrecision(18, 2);
                entity.Property(e => e.IgstAmount).HasPrecision(18, 2);
                entity.Property(e => e.TaxAmount).HasPrecision(18, 2);
                entity.Property(e => e.InvoiceDate).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<BillingInvoiceChargeEvent>(entity =>
            {
                entity.ToTable("BillingInvoiceChargeEvent");
                entity.HasKey(e => new { e.InvoiceId, e.ChargeEventId });
            });

            modelBuilder.Entity<BillingPayment>(entity =>
            {
                entity.ToTable("BillingPayment");
                entity.HasKey(e => e.PaymentId);
                entity.Property(e => e.Amount).HasPrecision(18, 2);
                entity.Property(e => e.PaidAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<BillingPaymentAllocation>(entity =>
            {
                entity.ToTable("BillingPaymentAllocation");
                entity.HasKey(e => e.AllocationId);
                entity.Property(e => e.AllocatedAmount).HasPrecision(18, 2);
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<BillingPaymentAllocationCharge>(entity =>
            {
                entity.ToTable("BillingPaymentAllocationCharge");
                entity.HasKey(e => e.AllocationChargeId);
                entity.Property(e => e.Amount).HasPrecision(18, 2);
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");

                // The DB has a real FK (FK_PAYALC_Allocation) but until this was added EF's model
                // didn't know about it, so SaveChanges couldn't order batched deletes correctly —
                // it could send the BillingPaymentAllocation DELETE before this table's child rows,
                // even when the code removes children first, causing a REFERENCE constraint
                // violation (hit in CancelAppointmentHandler / VoidExistingChargesAndRefundAsync /
                // DeleteBillingEventHandler, all of which delete both in one SaveChanges call).
                // Restrict (not Cascade): still gives EF correct ordering for explicit deletes of
                // both sides, without silently auto-deleting children the code didn't ask to remove.
                entity.HasOne<BillingPaymentAllocation>()
                      .WithMany()
                      .HasForeignKey(e => e.AllocationId)
                      .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<DiscountApproval>(entity =>
            {
                entity.ToTable("DiscountApproval");
                entity.HasKey(d => d.DiscountApprovalId);
                entity.Property(d => d.GrossAmount).HasPrecision(18, 2);
                entity.Property(d => d.RequestedDiscountAmount).HasPrecision(18, 2);
                entity.Property(d => d.RequestedDiscountPercent).HasPrecision(5, 2);
                entity.Property(d => d.CapPercent).HasPrecision(5, 2);
                entity.Property(d => d.OverByPercent).HasPrecision(5, 2);
                entity.Property(d => d.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<CreditApproval>(entity =>
            {
                entity.ToTable("CreditApproval");
                entity.HasKey(c => c.CreditApprovalId);
                entity.Property(c => c.RequestedAmount).HasPrecision(18, 2);
                entity.Property(c => c.ResultingCreditBalance).HasPrecision(18, 2);
                entity.Property(c => c.RequestedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.DecidedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Expense>(entity =>
            {
                entity.ToTable("Expense");
                entity.HasKey(e => e.ExpenseId);
                entity.Property(e => e.ExpenseDate).HasColumnType("date");
                entity.Property(e => e.CategoryCode).HasMaxLength(50).IsRequired();
                entity.Property(e => e.Vendor).HasMaxLength(200);
                entity.Property(e => e.Description).HasMaxLength(500);
                entity.Property(e => e.Amount).HasPrecision(18, 2);
                entity.Property(e => e.PaymentMode).HasMaxLength(20);
                entity.Property(e => e.StatusCode).HasMaxLength(20);
                entity.Property(e => e.ReferenceNo).HasMaxLength(100);
                entity.Property(e => e.Notes).HasMaxLength(500);
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<DoctorFee>(entity =>
            {
                entity.ToTable("DoctorFee");
                entity.HasKey(d => d.DoctorFeeId);
                entity.Property(d => d.FeeType).HasMaxLength(30).IsRequired();
                entity.Property(d => d.Amount).HasPrecision(18, 2);
                entity.Property(d => d.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.RowVersion).IsRowVersion();
                entity.HasIndex(d => new { d.HospitalId, d.DoctorId, d.FeeType }).IsUnique();
            });

            modelBuilder.Entity<HospitalSubscription>(entity =>
            {
                entity.ToTable("HospitalSubscriptions");
                entity.HasKey(e => e.HospitalSubscriptionId);
                entity.Property(e => e.HospitalSubscriptionId).HasDefaultValueSql("newid()");
                entity.Property(e => e.Status).HasMaxLength(50).IsRequired();
                entity.Property(e => e.TrialStartDate).HasColumnType("datetime2(3)").IsRequired(false);
                entity.Property(e => e.TrialEndDate).HasColumnType("datetime2(3)").IsRequired(false);
                entity.Property(e => e.SubscriptionStartDate).HasColumnType("datetime2(3)").IsRequired(false);
                entity.Property(e => e.SubscriptionEndDate).HasColumnType("datetime2(3)").IsRequired(false);
                entity.Property(e => e.NextBillingDate).HasColumnType("datetime2(3)").IsRequired(false);
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.ReferralCodeRedeemedAt).HasColumnType("datetime2(3)").IsRequired(false);

                entity.HasOne(e => e.Hospital)
                      .WithMany()
                      .HasForeignKey(e => e.HospitalId);
            });

            modelBuilder.Entity<HospitalSubscriptionPayment>(entity =>
            {
                entity.ToTable("HospitalSubscriptionPayments");
                entity.HasKey(e => e.PaymentId);
                entity.Property(e => e.PaymentId).HasDefaultValueSql("newid()");
                entity.Property(e => e.Amount).HasPrecision(18, 2);
                entity.Property(e => e.Reference).HasMaxLength(100).IsRequired();
                entity.Property(e => e.Status).HasMaxLength(50).IsRequired();
                entity.Property(e => e.SubmittedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.ReviewedAt).HasColumnType("datetime2(3)").IsRequired(false);
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.ProratedCreditAmount).HasPrecision(18, 2);
                entity.Property(e => e.IsProratedSwitch).HasDefaultValue(false);
            });

            modelBuilder.Entity<PublicPatientAuth>(entity =>
            {
                entity.ToTable("PublicPatientAuth");
                entity.HasKey(e => e.Mobile);
                entity.Property(e => e.Mobile).HasMaxLength(20);
                entity.Property(e => e.OtpSentAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.OtpExpireAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.OtpWindowStartAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.LastLoginAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            // Sign-up option A: a number being verified before any account exists (create_pending_signups_tables_2026_12.sql).
            modelBuilder.Entity<PendingSignup>(entity =>
            {
                entity.ToTable("PendingSignups");
                entity.HasKey(e => e.MobileNumber);
                entity.Property(e => e.MobileNumber).HasMaxLength(20);
                entity.Property(e => e.OtpHash).HasMaxLength(100);
                entity.Property(e => e.OtpExpireAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.VerifiedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                // Concurrency token: of parallel verify attempts only one saves (SignupOtpVerifyHandler), so the 5-guess lock holds.
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()").IsConcurrencyToken();
                entity.HasMany(e => e.Sends).WithOne().HasForeignKey(s => s.MobileNumber).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PendingSignupSend>(entity =>
            {
                entity.ToTable("PendingSignupSends");
                entity.HasKey(e => e.SendId);
                entity.Property(e => e.SendId).ValueGeneratedOnAdd();
                entity.Property(e => e.MobileNumber).HasMaxLength(20);
                entity.Property(e => e.SentAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.HasIndex(e => new { e.MobileNumber, e.SentAt });
            });

            // Own mobile/e-mail change with OTP (create_pending_contact_changes_2026_12.sql).
            modelBuilder.Entity<PendingContactChange>(entity =>
            {
                entity.ToTable("PendingContactChanges");
                entity.HasKey(e => new { e.UserId, e.Channel });
                entity.Property(e => e.Channel).HasMaxLength(10);
                entity.Property(e => e.NewValue).HasMaxLength(256);
                entity.Property(e => e.NewOtpHash).HasMaxLength(100);
                entity.Property(e => e.CurrentOtpHash).HasMaxLength(100);
                entity.Property(e => e.NewOtpExpireAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CurrentOtpExpireAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.LockedUntil).HasColumnType("datetime2(3)");
                entity.Property(e => e.LastSentAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.SendWindowStart).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                // Concurrency token: of parallel confirm attempts only one saves, so the 5-guess lock holds.
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()").IsConcurrencyToken();
            });

            modelBuilder.Entity<UserContactChangeLog>(entity =>
            {
                entity.ToTable("UserContactChangeLog");
                entity.HasKey(e => e.LogId);
                entity.Property(e => e.LogId).ValueGeneratedOnAdd();
                entity.Property(e => e.Channel).HasMaxLength(10);
                entity.Property(e => e.OldValue).HasMaxLength(256);
                entity.Property(e => e.NewValue).HasMaxLength(256);
                entity.Property(e => e.Method).HasMaxLength(30);
                entity.Property(e => e.ChangedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.HasIndex(e => new { e.UserId, e.ChangedAt });
            });

            modelBuilder.Entity<PatientDetailChangeLog>(entity =>
            {
                entity.ToTable("PatientDetailChangeLog");
                entity.HasKey(e => e.LogId);
                entity.Property(e => e.LogId).ValueGeneratedOnAdd();
                entity.Property(e => e.ChangedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.HasIndex(e => new { e.HospitalId, e.PatientId, e.ChangedAt });
            });

            modelBuilder.Entity<UserTokenRevocation>(entity =>
            {
                entity.ToTable("UserTokenRevocations");
                entity.HasKey(e => e.UserId);
                entity.Property(e => e.Reason).HasMaxLength(60);
                entity.Property(e => e.ValidAfter).HasColumnType("datetime2(3)");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<WebsiteVisit>(entity =>
            {
                entity.ToTable("WebsiteVisits");
                entity.HasKey(e => e.VisitId);
                entity.Property(e => e.VisitId).HasDefaultValueSql("newsequentialid()");
                entity.Property(e => e.VisitedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<PatientHealthLockerDocument>(entity =>
            {
                entity.ToTable("PatientHealthLockerDocuments");
                entity.HasKey(e => e.DocumentId);
                entity.Property(e => e.DocumentId).HasDefaultValueSql("newsequentialid()");
                entity.Property(e => e.UploadedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<PatientAccountProfile>(entity =>
            {
                entity.ToTable("PatientAccountProfiles");
                entity.HasKey(e => e.Mobile);
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<PatientFamilyMember>(entity =>
            {
                entity.ToTable("PatientFamilyMembers");
                entity.HasKey(e => e.MemberId);
                entity.Property(e => e.MemberId).HasDefaultValueSql("newsequentialid()");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<HospitalEmergencySetting>(entity =>
            {
                entity.ToTable("HospitalEmergencySettings");
                entity.HasKey(e => e.SettingId);
                entity.Property(e => e.SettingId).HasDefaultValueSql("newsequentialid()");
                entity.Property(e => e.Latitude).HasColumnType("decimal(9,6)");
                entity.Property(e => e.Longitude).HasColumnType("decimal(9,6)");
                entity.Property(e => e.OpenTime).HasColumnType("time(0)");
                entity.Property(e => e.CloseTime).HasColumnType("time(0)");
                entity.Property(e => e.TermsAcceptedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.VerifiedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.HasOne(e => e.Hospital).WithMany().HasForeignKey(e => e.HospitalId);
            });

            modelBuilder.Entity<EmergencyAlert>(entity =>
            {
                entity.ToTable("EmergencyAlerts");
                entity.HasKey(e => e.EmergencyAlertId);
                entity.Property(e => e.EmergencyAlertId).HasDefaultValueSql("newsequentialid()");
                entity.Property(e => e.DistanceKm).HasColumnType("decimal(7,2)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<HospitalVisitGuide>(entity =>
            {
                entity.ToTable("HospitalVisitGuides");
                entity.HasKey(e => e.HospitalId);
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<AppointmentJourney>(entity =>
            {
                entity.ToTable("AppointmentJourneys");
                entity.HasKey(e => e.ApptId);
                entity.Property(e => e.DistanceKm).HasColumnType("decimal(6,1)");
                foreach (var col in new[] { "PlannedLeaveAt", "StartedAt", "EtaAt", "ArrivedAt", "LeaveReminderSentAt" })
                    entity.Property(col).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<PatientAppProfile>(entity =>
            {
                entity.ToTable("PatientAppProfiles");
                entity.HasKey(e => e.Mobile);
                entity.Property(e => e.HomeLatitude).HasColumnType("decimal(9,6)");
                entity.Property(e => e.HomeLongitude).HasColumnType("decimal(9,6)");
                entity.Property(e => e.LastBookedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.RemindersOptInAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.OnboardingCompletedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<PatientAppDevice>(entity =>
            {
                entity.ToTable("PatientAppDevices");
                entity.HasKey(e => e.DeviceId);
                entity.Property(e => e.DeviceId).HasDefaultValueSql("newsequentialid()");
                entity.HasIndex(e => new { e.Mobile, e.InstallationId }).IsUnique();
                entity.Property(e => e.FirstSeenAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
                entity.Property(e => e.LastSeenAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<AnalyticsEvent>(entity =>
            {
                entity.ToTable("AnalyticsEvents");
                entity.HasKey(e => e.EventId);
                entity.Property(e => e.EventId).HasDefaultValueSql("newsequentialid()");
                entity.Property(e => e.OccurredAt).HasColumnType("datetime2(3)").HasDefaultValueSql("sysutcdatetime()");
            });

            modelBuilder.Entity<Store>(entity =>
            {
                entity.ToTable("Store");
                entity.HasKey(s => s.StoreId);
                entity.Property(s => s.MinTempCelsius).HasPrecision(5, 2);
                entity.Property(s => s.MaxTempCelsius).HasPrecision(5, 2);
                entity.Property(s => s.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Batch>(entity =>
            {
                entity.ToTable("Batch");
                entity.HasKey(b => b.BatchId);
                entity.Property(b => b.UnitCost).HasPrecision(18, 2);
                entity.Property(b => b.ReceivedQty).HasPrecision(18, 3);
                entity.Property(b => b.RemainingQty).HasPrecision(18, 3);
                entity.Property(b => b.ManufactureDate).HasColumnType("datetime2(3)");
                entity.Property(b => b.ExpiryDate).HasColumnType("datetime2(3)");
                entity.Property(b => b.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Vendor>(entity =>
            {
                entity.ToTable("Vendor");
                entity.HasKey(v => v.VendorId);
                entity.Property(v => v.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(v => v.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(v => v.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Indent>(entity =>
            {
                entity.ToTable("Indent");
                entity.HasKey(i => i.IndentId);
                entity.Property(i => i.RequestedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.ApprovedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<IndentLine>(entity =>
            {
                entity.ToTable("IndentLine");
                entity.HasKey(l => l.IndentLineId);
                entity.Property(l => l.Qty).HasPrecision(18, 3);
            });

            modelBuilder.Entity<PurchaseOrder>(entity =>
            {
                entity.ToTable("PurchaseOrder");
                entity.HasKey(p => p.PurchaseOrderId);
                entity.Property(p => p.OrderedAt).HasColumnType("datetime2(3)");
                entity.Property(p => p.ApprovedAt).HasColumnType("datetime2(3)");
                entity.Property(p => p.ExpectedDeliveryDate).HasColumnType("datetime2(3)");
                entity.Property(p => p.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(p => p.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(p => p.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PurchaseOrderLine>(entity =>
            {
                entity.ToTable("PurchaseOrderLine");
                entity.HasKey(l => l.PurchaseOrderLineId);
                entity.Property(l => l.Qty).HasPrecision(18, 3);
                entity.Property(l => l.Rate).HasPrecision(18, 2);
                entity.Property(l => l.ReceivedQty).HasPrecision(18, 3);
                entity.Property(l => l.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<GoodsReceiptNote>(entity =>
            {
                entity.ToTable("GoodsReceiptNote");
                entity.HasKey(g => g.GrnId);
                entity.Property(g => g.InvoiceAmount).HasPrecision(18, 2);
                entity.Property(g => g.InvoiceDate).HasColumnType("datetime2(3)");
                entity.Property(g => g.ReceivedAt).HasColumnType("datetime2(3)");
                entity.Property(g => g.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(g => g.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<GoodsReceiptNoteLine>(entity =>
            {
                entity.ToTable("GoodsReceiptNoteLine");
                entity.HasKey(l => l.GrnLineId);
                entity.Property(l => l.Qty).HasPrecision(18, 3);
                entity.Property(l => l.Rate).HasPrecision(18, 2);
                entity.Property(l => l.ManufactureDate).HasColumnType("datetime2(3)");
                entity.Property(l => l.ExpiryDate).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<Equipment>(entity =>
            {
                entity.ToTable("Equipment");
                entity.HasKey(e => e.EquipmentId);
                entity.Property(e => e.InstalledAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.WarrantyEndAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.AmcEndAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.LastServiceAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.NextDueAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<MaintenanceLog>(entity =>
            {
                entity.ToTable("MaintenanceLog");
                entity.HasKey(m => m.MaintenanceLogId);
                entity.Property(m => m.Cost).HasPrecision(18, 2);
                entity.Property(m => m.PerformedAt).HasColumnType("datetime2(3)");
                entity.Property(m => m.NextDueAtOverride).HasColumnType("datetime2(3)");
                entity.Property(m => m.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(m => m.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<StockLevel>(entity =>
            {
                entity.ToTable("StockLevel");
                entity.HasKey(s => s.StockLevelId);
                entity.Property(s => s.QtyOnHand).HasPrecision(18, 3);
                entity.Property(s => s.UpdatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<NarcoticRegisterEntry>(entity =>
            {
                entity.ToTable("NarcoticRegisterEntry");
                entity.HasKey(n => n.RegisterEntryId);
                entity.Property(n => n.Qty).HasPrecision(18, 3);
                entity.Property(n => n.BalanceAfter).HasPrecision(18, 3);
                entity.Property(n => n.RecordedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<ColdChainTempLog>(entity =>
            {
                entity.ToTable("ColdChainTempLog");
                entity.HasKey(c => c.LogId);
                entity.Property(c => c.TempCelsius).HasPrecision(5, 2);
                entity.Property(c => c.RecordedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<InventoryItem>(entity =>
            {
                entity.ToTable("InventoryItem");
                entity.HasKey(i => i.InventoryItemId);
                entity.Property(i => i.DefaultRate).HasPrecision(18, 2);
                entity.Property(i => i.GstSlabPercent).HasPrecision(5, 2);
                entity.Property(i => i.CurrentStock).HasPrecision(18, 3);
                entity.Property(i => i.MinStockLevel).HasPrecision(18, 3);
                entity.Property(i => i.ReorderQty).HasPrecision(18, 3);
                entity.Property(i => i.MaxStockLevel).HasPrecision(18, 3);
                entity.Property(i => i.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<InventoryMovement>(entity =>
            {
                entity.ToTable("InventoryMovement");
                entity.HasKey(m => m.InventoryMovementId);
                entity.Property(m => m.Qty).HasPrecision(18, 3);
                entity.Property(m => m.UnitCost).HasPrecision(18, 2);
                entity.Property(m => m.ExpiryDate).HasColumnType("datetime2(3)");
                entity.Property(m => m.MovedAt).HasColumnType("datetime2(3)");
                entity.Property(m => m.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<BloodBag>(entity =>
            {
                entity.ToTable("BloodBag");
                entity.HasKey(b => b.BloodBagId);
                entity.Property(b => b.VolumeMl).HasPrecision(18, 2);
                entity.Property(b => b.UnitRate).HasPrecision(18, 2);
                entity.Property(b => b.GstSlabPercent).HasPrecision(5, 2);
                entity.Property(b => b.CollectedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.ExpiresAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.ReservedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.DiscardedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<TransfusionEvent>(entity =>
            {
                entity.ToTable("TransfusionEvent");
                entity.HasKey(t => t.TransfusionEventId);
                entity.Property(t => t.VolumeGivenMl).HasPrecision(18, 2);
                entity.Property(t => t.StartedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.EndedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<OperationTheatre>(entity =>
            {
                entity.ToTable("OperationTheatre");
                entity.HasKey(t => t.TheatreId);
                entity.Property(t => t.Price).HasPrecision(18, 2);
                entity.Property(t => t.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(t => t.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<SurgeryCase>(entity =>
            {
                entity.ToTable("SurgeryCase");
                entity.HasKey(s => s.SurgeryCaseId);
                entity.Property(s => s.RequestedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<SurgeryStatusHistory>(entity =>
            {
                entity.ToTable("SurgeryStatusHistory");
                entity.HasKey(h => h.HistoryId);
                entity.Property(h => h.ChangedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<OTBooking>(entity =>
            {
                entity.ToTable("OTBooking");
                entity.HasKey(b => b.OTBookingId);
                entity.Property(b => b.ScheduledStart).HasColumnType("datetime2(3)");
                entity.Property(b => b.ScheduledEnd).HasColumnType("datetime2(3)");
                entity.Property(b => b.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(b => b.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<PreOpAssessment>(entity =>
            {
                entity.ToTable("PreOpAssessment");
                entity.HasKey(p => p.PreOpAssessmentId);
                entity.Property(p => p.AssessedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<SurgicalSafetyChecklist>(entity =>
            {
                entity.ToTable("SurgicalSafetyChecklist");
                entity.HasKey(c => c.ChecklistId);
                entity.Property(c => c.SignInCompletedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.TimeOutCompletedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.SignOutCompletedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<IntraOpRecord>(entity =>
            {
                entity.ToTable("IntraOpRecord");
                entity.HasKey(r => r.IntraOpRecordId);
                entity.Property(r => r.EstimatedBloodLossMl).HasPrecision(18, 2);
                entity.Property(r => r.AnaesthesiaStartAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.AnaesthesiaEndAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.SurgeryStartAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.SurgeryEndAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RecordedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<IntraOpItemUsage>(entity =>
            {
                entity.ToTable("IntraOpItemUsage");
                entity.HasKey(u => u.IntraOpItemUsageId);
                entity.Property(u => u.Qty).HasPrecision(18, 3);
                entity.Property(u => u.UnitRate).HasPrecision(18, 2);
                entity.Property(u => u.RecordedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<InstrumentSet>(entity =>
            {
                entity.ToTable("InstrumentSet");
                entity.HasKey(s => s.InstrumentSetId);
                entity.Property(s => s.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<SterilizationCycle>(entity =>
            {
                entity.ToTable("SterilizationCycle");
                entity.HasKey(c => c.SterilizationCycleId);
                entity.Property(c => c.StartedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.EndedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<SterilizationCycleItem>(entity =>
            {
                entity.ToTable("SterilizationCycleItem");
                entity.HasKey(i => i.SterilizationCycleItemId);
            });

            modelBuilder.Entity<InstrumentSetMovement>(entity =>
            {
                entity.ToTable("InstrumentSetMovement");
                entity.HasKey(m => m.InstrumentSetMovementId);
                entity.Property(m => m.MovedAt).HasColumnType("datetime2(3)");
                entity.Property(m => m.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<IcuLevelOfCare>(entity =>
            {
                entity.ToTable("IcuLevelOfCare");
                entity.HasKey(l => l.IcuLevelOfCareId);
                entity.Property(l => l.AssessedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<ApacheIIScore>(entity =>
            {
                entity.ToTable("ApacheIIScore");
                entity.HasKey(a => a.ApacheIIScoreId);
                entity.Property(a => a.Temperature).HasPrecision(5, 2);
                entity.Property(a => a.FiO2).HasPrecision(5, 2);
                entity.Property(a => a.PaO2).HasPrecision(6, 2);
                entity.Property(a => a.ArterialPh).HasPrecision(4, 2);
                entity.Property(a => a.SerumPotassium).HasPrecision(4, 2);
                entity.Property(a => a.SerumCreatinine).HasPrecision(5, 2);
                entity.Property(a => a.Hematocrit).HasPrecision(5, 2);
                entity.Property(a => a.Wbc).HasPrecision(6, 2);
                entity.Property(a => a.ScoredAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(a => a.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<SofaScore>(entity =>
            {
                entity.ToTable("SofaScore");
                entity.HasKey(s => s.SofaScoreId);
                entity.Property(s => s.PaO2FiO2Ratio).HasPrecision(6, 2);
                entity.Property(s => s.PlateletsCount).HasPrecision(8, 2);
                entity.Property(s => s.BilirubinMgDl).HasPrecision(5, 2);
                entity.Property(s => s.CreatinineMgDl).HasPrecision(5, 2);
                entity.Property(s => s.UrineOutputMlPerDay).HasPrecision(8, 2);
                entity.Property(s => s.ScoredAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(s => s.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<VentilatorSettings>(entity =>
            {
                entity.ToTable("VentilatorSettings");
                entity.HasKey(v => v.VentilatorSettingsId);
                entity.Property(v => v.FiO2Percent).HasPrecision(5, 2);
                entity.Property(v => v.PeepCmH2o).HasPrecision(5, 2);
                entity.Property(v => v.TidalVolumeMl).HasPrecision(7, 2);
                entity.Property(v => v.PeakInspiratoryPressure).HasPrecision(5, 2);
                entity.Property(v => v.PlateauPressure).HasPrecision(5, 2);
                entity.Property(v => v.ScoredAt).HasColumnType("datetime2(3)");
                entity.Property(v => v.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(v => v.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<WeaningAssessment>(entity =>
            {
                entity.ToTable("WeaningAssessment");
                entity.HasKey(w => w.WeaningAssessmentId);
                entity.Property(w => w.AssessedAt).HasColumnType("datetime2(3)");
                entity.Property(w => w.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(w => w.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<EarlyWarningScore>(entity =>
            {
                entity.ToTable("EarlyWarningScore");
                entity.HasKey(e => e.ScoreId);
                entity.Property(e => e.Spo2).HasPrecision(5, 2);
                entity.Property(e => e.TemperatureC).HasPrecision(5, 2);
                entity.Property(e => e.ScoredAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(e => e.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<ClinicalPredictionFeedback>(entity =>
            {
                entity.ToTable("ClinicalPredictionFeedback");
                entity.HasKey(f => f.FeedbackId);
                entity.Property(f => f.FeedbackId).ValueGeneratedOnAdd();
                entity.Property(f => f.ModelKey).HasMaxLength(40);
                entity.Property(f => f.Band).HasMaxLength(20);
                entity.Property(f => f.Response).HasMaxLength(20);
                entity.Property(f => f.Reason).HasMaxLength(500);
                entity.Property(f => f.CreatedBy).HasMaxLength(200);
                entity.Property(f => f.CreatedAt).HasColumnType("datetime2(3)");
            });

            modelBuilder.Entity<RapidResponseActivation>(entity =>
            {
                entity.ToTable("RapidResponseActivation");
                entity.HasKey(r => r.ActivationId);
                entity.Property(r => r.CalledAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.ArrivedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.ResolvedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<DeviceAssignment>(entity =>
            {
                entity.ToTable("DeviceAssignment");
                entity.HasKey(d => d.DeviceAssignmentId);
                entity.Property(d => d.InsertedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.RemovedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(d => d.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<DeviceCareBundleCheck>(entity =>
            {
                entity.ToTable("DeviceCareBundleCheck");
                entity.HasKey(c => c.CheckId);
                entity.Property(c => c.CheckedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<InfectionEvent>(entity =>
            {
                entity.ToTable("InfectionEvent");
                entity.HasKey(i => i.InfectionEventId);
                entity.Property(i => i.DiagnosedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(i => i.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<ChargeMasterPayerRate>(entity =>
            {
                entity.ToTable("ChargeMasterPayerRate");
                entity.HasKey(r => r.ChargeMasterPayerRateId);
                entity.Property(r => r.OverrideRate).HasPrecision(18, 2);
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<RoomClassRateMultiplier>(entity =>
            {
                entity.ToTable("RoomClassRateMultiplier");
                entity.HasKey(r => r.RoomClassRateMultiplierId);
                entity.Property(r => r.MultiplierPercent).HasPrecision(6, 2);
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(r => r.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<ConsultantIncentiveLedger>(entity =>
            {
                entity.ToTable("ConsultantIncentiveLedger");
                entity.HasKey(c => c.ConsultantIncentiveLedgerId);
                entity.Property(c => c.IncentiveAmount).HasPrecision(18, 2);
                entity.Property(c => c.TdsAmount).HasPrecision(18, 2);
                entity.Property(c => c.AccruedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.PaidAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CancelledAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.UpdatedAt).HasColumnType("datetime2(3)");
                entity.Property(c => c.RowVersion).IsRowVersion();
            });

            base.OnModelCreating(modelBuilder);
        }

        // Unclaimed doctors (1HMSDatabase unclaimed_doctors_2026_11.sql). Times are datetime2(3) UTC; the visit and follow-up
        // days are India dates (DATE columns).
        private static void ConfigureUnclaimed(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<UnclaimedClinic>(e =>
            {
                e.ToTable("UnclaimedClinics");
                e.HasKey(x => x.ClinicId);
                e.Property(x => x.Latitude).HasPrecision(9, 6);
                e.Property(x => x.Longitude).HasPrecision(9, 6);
            });
            modelBuilder.Entity<UnclaimedDoctor>(e =>
            {
                e.ToTable("UnclaimedDoctors");
                e.HasKey(x => x.DoctorId);
                e.HasIndex(x => x.Slug).IsUnique();
            });
            modelBuilder.Entity<UnclaimedChamber>(e =>
            {
                e.ToTable("UnclaimedChambers");
                e.HasKey(x => x.ChamberId);
                e.Property(x => x.Fee).HasPrecision(10, 2);
            });
            modelBuilder.Entity<AppointmentRequest>(e =>
            {
                e.ToTable("AppointmentRequests");
                e.HasKey(x => x.RequestId);
                e.HasIndex(x => x.Reference).IsUnique();
                e.Property(x => x.PreferredDate).HasColumnType("date");
                e.Property(x => x.ConfirmedDate).HasColumnType("date");
                e.Property(x => x.SuggestedDate).HasColumnType("date");
                e.Property(x => x.FollowUpDueOn).HasColumnType("date");
            });
            modelBuilder.Entity<AppointmentRequestEvent>(e => { e.ToTable("AppointmentRequestEvents"); e.HasKey(x => x.EventId); });
            modelBuilder.Entity<ClinicRequestLink>(e => { e.ToTable("ClinicRequestLinks"); e.HasKey(x => x.LinkId); });
            modelBuilder.Entity<UnclaimedLead>(e => { e.ToTable("UnclaimedLeads"); e.HasKey(x => x.LeadId); });
            modelBuilder.Entity<HelpCall>(e =>
            {
                e.ToTable("HelpCalls");
                e.HasKey(x => x.CallId);
                e.HasIndex(x => x.Reference).IsUnique();
            });
            modelBuilder.Entity<HelpCallEvent>(e => { e.ToTable("HelpCallEvents"); e.HasKey(x => x.EventId); });
            modelBuilder.Entity<DoctorClaim>(e => { e.ToTable("DoctorClaims"); e.HasKey(x => x.ClaimId); });

            // The foreign keys the database has (unclaimed_doctors_2026_11.sql, unclaimed_doctors_claims_2026_12.sql). Without them EF
            // does not know a chamber needs its doctor and clinic first, or an event its request, and may insert them in the wrong
            // order, which SQL Server refuses (the in-memory test database never checks). No navigation properties are added.
            modelBuilder.Entity<UnclaimedClinic>().HasOne<Hospital>().WithMany().HasForeignKey(x => x.LinkedHospitalId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<UnclaimedDoctor>().HasOne<MedicalSpeciality>().WithMany().HasForeignKey(x => x.SpecialityId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<UnclaimedDoctor>().HasOne<Doctor>().WithMany().HasForeignKey(x => x.ClaimedDoctorId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<UnclaimedChamber>().HasOne<UnclaimedDoctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<UnclaimedChamber>().HasOne<UnclaimedClinic>().WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<AppointmentRequest>().HasOne<UnclaimedDoctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<AppointmentRequest>().HasOne<UnclaimedChamber>().WithMany().HasForeignKey(x => x.ChamberId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<AppointmentRequest>().HasOne<AppointmentRequest>().WithMany().HasForeignKey(x => x.RebookOfRequestId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<AppointmentRequest>().HasOne<HelpCall>().WithMany().HasForeignKey(x => x.HelpCallId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<AppointmentRequestEvent>().HasOne<AppointmentRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<ClinicRequestLink>().HasOne<AppointmentRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<UnclaimedLead>().HasOne<UnclaimedDoctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<UnclaimedLead>().HasOne<UnclaimedClinic>().WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<HelpCall>().HasOne<AppointmentRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<HelpCallEvent>().HasOne<HelpCall>().WithMany().HasForeignKey(x => x.CallId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<DoctorClaim>().HasOne<UnclaimedDoctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        }
    }
}
