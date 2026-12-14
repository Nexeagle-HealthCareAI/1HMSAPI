using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Services.Fhir
{
    /// <summary>BirthYear is used only when BirthDate is unknown: a patient registered with an age alone
    /// still shows a year of birth in the PHR app, and discovery matches on that year.</summary>
    public sealed record FhirPatient(string PatientId, string? Name, string? Gender, DateTime? BirthDate, string? AbhaNumber, string? AbhaAddress, int? BirthYear = null);
    public sealed record FhirAuthor(string Id, string? Name, string? RegistrationNumber);
    /// <summary>The address and phone are what the PHR app prints under the facility name.</summary>
    public sealed record FhirFacility(string Id, string Name, string? HipId, string? Line = null, string? City = null, string? State = null, string? Pincode = null, string? Phone = null);
    public sealed record FhirMedicine(string? Name, string? Dosage, string? Frequency, string? Duration, string? Route, string? Instructions);

    /// <summary>What the printed (PDF) copy adds to a record's identity block. NHA's M2 workbook asks each
    /// PDF to carry the patient's name, age, gender, mobile, ABHA number and ABHA address, and the
    /// doctor's name and speciality.</summary>
    public sealed record FhirPrint(string? Age, string? Mobile, string? DoctorQualification, string? DoctorSpeciality);

    /// <summary>What every record needs: whose it is, who wrote it, where, when, and our reference.
    /// With <see cref="Print"/> set, each record also carries its PDF copy.</summary>
    public sealed record FhirContext(FhirPatient Patient, FhirAuthor Author, FhirFacility Facility, DateTime WhenUtc, string Reference, FhirPrint? Print = null);

    public sealed record FhirConsultation(
        string? ChiefComplaint, string? History, string? Examination, string? Diagnosis,
        IReadOnlyList<FhirMedicine> Medicines, DateTime? FollowUpDate, string? FollowUpNotes, string? Advice);

    /// <summary>A vaccine recorded on a visit. Status as the prescription pad stores it ("given", "advised"...).</summary>
    public sealed record FhirVaccine(string Name, string? Status, DateTime? Date, int? DoseNumber, DateTime? NextDue);

    /// <summary>A document already held as a file: an upload, a scan.</summary>
    public sealed record FhirFile(string Title, string ContentType, byte[] Data, DateTime? CreatedUtc);

    public sealed record FhirInvoiceLine(string Name, string? Category, decimal Quantity, decimal Rate, decimal Discount, decimal Cgst, decimal Sgst, decimal Igst);

    public sealed record FhirInvoice(string Number, string? Kind, IReadOnlyList<FhirInvoiceLine> Lines, decimal Net, decimal Tax, decimal Gross);

    public sealed record FhirDischarge(
        string? ChiefComplaint, string? History, string? CourseInHospital, string? Procedures, string? FinalDiagnosis,
        string? Icd10Code, string? Icd10Name, string? ConditionAtDischarge, string? FollowUp, string? Diet, string? Activity,
        IReadOnlyList<FhirMedicine> Medicines, DateTime? AdmittedUtc = null);

    public sealed record FhirVitals(decimal? Systolic, decimal? Diastolic, decimal? Pulse, decimal? TempC, decimal? Spo2,
        decimal? RespiratoryRate, decimal? HeightCm, decimal? WeightKg, decimal? Bmi)
    {
        public bool IsEmpty => new[] { Systolic, Diastolic, Pulse, TempC, Spo2, RespiratoryRate, HeightCm, WeightKg, Bmi }.All(v => v == null || v == 0);
    }

    /// <summary>
    /// ABDM FHIR document bundles (NRCES profiles, R4) built as plain JSON, as the abdm-fhir skill
    /// allows when the codebase has no FHIR library. Pure: our data in, a bundle out.
    /// Rules kept here: the Composition is the first entry; every reference points at a resource
    /// in the same bundle; nothing is written as an empty value; and no clinical code is invented —
    /// free text stays text, and only codes we actually hold (ICD-10 on a discharge) or that name a
    /// fixed measurement (LOINC for vitals) or document type (SNOMED CT) are used.
    /// Not yet run through the official HL7 validator with the NRCES guide.
    /// </summary>
    public static class AbdmFhir
    {
        private const string Nrces = "https://nrces.in/ndhm/fhir/r4/StructureDefinition/";
        private const string Snomed = "http://snomed.info/sct";
        private const string Loinc = "http://loinc.org";
        private const string Ucum = "http://unitsofmeasure.org";
        private const string OurSystem = "https://nexeagle.com/1hms/";
        private const string NdhmIdentifierType = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-identifier-type-code";

        // ---- the eight record types ----------------------------------------------------------

        public static JsonObject Prescription(FhirContext context, IEnumerable<FhirMedicine> medicines, string? diagnosis)
        {
            var bundle = new Builder(context, "PrescriptionRecord", "440545006", "Prescription record", "Prescription");
            var entries = medicines.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(m => bundle.Add(MedicationRequest(bundle, m))).ToList();
            // The PrescriptionRecord section holds MedicationRequests only (closed slicing), so the diagnosis is each
            // medicine's reason rather than an entry of its own.
            if (!string.IsNullOrWhiteSpace(diagnosis) && entries.Count > 0)
            {
                var condition = bundle.Add(Condition(bundle, diagnosis!, null, null));
                foreach (var request in entries)
                    request["reasonReference"] = new JsonArray(bundle.ReferenceTo(condition));
            }
            if (context.Print != null)
            {
                var pdf = Pdf(context, "Prescription", new[]
                {
                    new AbdmPdfSection("Diagnosis", Lines(diagnosis)),
                    new AbdmPdfSection("Medicines", medicines.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(MedicineLine).ToList())
                });
                entries.Add(bundle.Add(Binary(pdf)));
            }
            bundle.Section("Prescription record", "440545006", "Prescription record", entries, null);
            return bundle.Build();
        }

        public static JsonObject DiagnosticReport(FhirContext context, string reportNumber, IEnumerable<string> testNames, string? conclusion)
        {
            var bundle = new Builder(context, "DiagnosticReportRecord", "721981007", "Diagnostic studies report", "Diagnostic Report");
            var tests = string.Join(", ", testNames.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct());
            var report = Resource("DiagnosticReport", "DiagnosticReportLab");
            report["identifier"] = new JsonArray(Identifier(OurSystem + "lab-report", reportNumber));
            report["status"] = "final";
            report["code"] = new JsonObject { ["text"] = string.IsNullOrEmpty(tests) ? "Laboratory report" : tests };
            report["subject"] = bundle.PatientReference();
            report["effectiveDateTime"] = Instant(context.WhenUtc);
            report["issued"] = Instant(context.WhenUtc);
            report["performer"] = new JsonArray(bundle.FacilityReference());
            report["resultsInterpreter"] = new JsonArray(bundle.AuthorReference());
            Put(report, "conclusion", conclusion);
            // DiagnosticReportLab needs at least one result. We hold test names, not coded values: one Observation per test,
            // named in text only (no invented LOINC), with the finding left to the report's conclusion.
            var names = testNames.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct().ToList();
            if (names.Count == 0)
                names.Add("Laboratory report");
            var results = new JsonArray();
            foreach (var name in names)
            {
                var result = Resource("Observation", "Observation");
                result["status"] = "final";
                result["code"] = new JsonObject { ["text"] = name };
                result["subject"] = bundle.PatientReference();
                result["effectiveDateTime"] = Instant(context.WhenUtc);
                result["performer"] = new JsonArray(bundle.FacilityReference());
                result["note"] = new JsonArray(new JsonObject { ["text"] = "See the report's conclusion for the finding." });
                results.Add(bundle.ReferenceTo(bundle.Add(result)));
            }
            report["result"] = results;
            var reportEntries = new List<JsonObject> { bundle.Add(report) };
            if (context.Print != null)
            {
                var pdf = Pdf(context, "Diagnostic Report", new[]
                {
                    new AbdmPdfSection("Report number", Lines(reportNumber)),
                    new AbdmPdfSection("Tests", names),
                    new AbdmPdfSection("Conclusion", Lines(conclusion))
                });
                reportEntries.Add(bundle.Add(PdfReference(bundle, "Diagnostic Report", pdf)));
            }
            bundle.Section("Diagnostic report", "721981007", "Diagnostic studies report", reportEntries, null);
            return bundle.Build();
        }

        public static JsonObject DischargeSummary(FhirContext context, FhirDischarge discharge)
        {
            var bundle = new Builder(context, "DischargeSummaryRecord", "373942005", "Discharge summary", "Discharge Summary");
            var encounter = Resource("Encounter", "Encounter");
            encounter["identifier"] = new JsonArray(Identifier(OurSystem + "admission", context.Reference));
            encounter["status"] = "finished";
            encounter["class"] = new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/v3-ActCode", ["code"] = "IMP", ["display"] = "inpatient encounter" };
            encounter["subject"] = bundle.PatientReference();
            // The stay runs from admission to discharge. The PHR app shows the start as the visit date,
            // and read 1 Jan 0001 when only the end was sent (M2 evidence, 10 Dec 2026).
            var admitted = discharge.AdmittedUtc is { } a && a > DateTime.MinValue && a <= context.WhenUtc ? a : context.WhenUtc;
            encounter["period"] = new JsonObject { ["start"] = Instant(admitted), ["end"] = Instant(context.WhenUtc) };
            bundle.SetEncounter(bundle.Add(encounter));

            if (!string.IsNullOrWhiteSpace(discharge.ChiefComplaint))
                bundle.Section("Chief complaints", "422843007", "Chief complaint section",
                    new List<JsonObject> { bundle.Add(Condition(bundle, discharge.ChiefComplaint!, null, null)) }, null);

            var diagnosis = !string.IsNullOrWhiteSpace(discharge.FinalDiagnosis) ? discharge.FinalDiagnosis : discharge.Icd10Name;
            var history = JoinText(("History", discharge.History), ("Course in hospital", discharge.CourseInHospital), ("Condition at discharge", discharge.ConditionAtDischarge));
            if (!string.IsNullOrWhiteSpace(diagnosis))
                bundle.Section("Medical history", "1003642006", "Past medical history section",
                    new List<JsonObject> { bundle.Add(Condition(bundle, diagnosis!, discharge.Icd10Code, discharge.Icd10Name)) }, history);

            if (!string.IsNullOrWhiteSpace(discharge.Procedures))
            {
                var procedure = Resource("Procedure", "Procedure");
                procedure["status"] = "completed";
                procedure["code"] = new JsonObject { ["text"] = discharge.Procedures!.Trim() };
                procedure["subject"] = bundle.PatientReference();
                bundle.Section("Procedures", "1003640003", "History of past procedure section", new List<JsonObject> { bundle.Add(procedure) }, null);
            }

            var medicines = discharge.Medicines.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(m => bundle.Add(MedicationRequest(bundle, m))).ToList();
            if (medicines.Count > 0)
                bundle.Section("Medications", "1003606003", "Medication history section", medicines, null);

            var plan = JoinText(("Follow-up", discharge.FollowUp), ("Diet", discharge.Diet), ("Activity", discharge.Activity));
            if (plan != null)
            {
                var carePlan = Resource("CarePlan", "CarePlan");
                carePlan["status"] = "active";
                carePlan["intent"] = "plan";
                carePlan["title"] = "Advice on discharge";
                carePlan["description"] = plan;
                carePlan["subject"] = bundle.PatientReference();
                bundle.Section("Care plan", "734163000", "Care plan", new List<JsonObject> { bundle.Add(carePlan) }, null);
            }

            if (context.Print != null)
            {
                var pdf = Pdf(context, "Discharge Summary", new[]
                {
                    new AbdmPdfSection("Chief complaints", Lines(discharge.ChiefComplaint)),
                    new AbdmPdfSection("History", Lines(discharge.History)),
                    new AbdmPdfSection("Final diagnosis", Lines(JoinWords(diagnosis, string.IsNullOrWhiteSpace(discharge.Icd10Code) ? null : $"ICD-10 {discharge.Icd10Code}"))),
                    new AbdmPdfSection("Course in hospital", Lines(discharge.CourseInHospital)),
                    new AbdmPdfSection("Procedures", Lines(discharge.Procedures)),
                    new AbdmPdfSection("Condition at discharge", Lines(discharge.ConditionAtDischarge)),
                    new AbdmPdfSection("Medicines on discharge", discharge.Medicines.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(MedicineLine).ToList()),
                    new AbdmPdfSection("Advice", Lines(plan))
                });
                bundle.Section("Document Reference", "373942005", "Discharge summary", new List<JsonObject> { bundle.Add(PdfReference(bundle, "Discharge Summary", pdf)) }, null);
            }
            return bundle.Build();
        }

        public static JsonObject WellnessRecord(FhirContext context, FhirVitals vitals)
        {
            var bundle = new Builder(context, "WellnessRecord", null, null, "Wellness Record");

            var signs = new List<JsonObject>();
            if (Has(vitals.Systolic) && Has(vitals.Diastolic))
            {
                var pressure = Observation(bundle, "ObservationVitalSigns", "vital-signs", "85354-9", "Blood pressure panel with all children optional");
                pressure["component"] = new JsonArray(
                    new JsonObject { ["code"] = Concept(Loinc, "8480-6", "Systolic blood pressure"), ["valueQuantity"] = Quantity(vitals.Systolic!.Value, "mm[Hg]", "mm[Hg]") },
                    new JsonObject { ["code"] = Concept(Loinc, "8462-4", "Diastolic blood pressure"), ["valueQuantity"] = Quantity(vitals.Diastolic!.Value, "mm[Hg]", "mm[Hg]") });
                signs.Add(bundle.Add(pressure));
            }
            AddQuantity(bundle, signs, "ObservationVitalSigns", "vital-signs", vitals.Pulse, "8867-4", "Heart rate", "beats/minute", "/min");
            AddQuantity(bundle, signs, "ObservationVitalSigns", "vital-signs", vitals.RespiratoryRate, "9279-1", "Respiratory rate", "breaths/minute", "/min");
            AddQuantity(bundle, signs, "ObservationVitalSigns", "vital-signs", vitals.TempC, "8310-5", "Body temperature", "Cel", "Cel");
            AddQuantity(bundle, signs, "ObservationVitalSigns", "vital-signs", vitals.Spo2, "59408-5", "Oxygen saturation in Arterial blood by Pulse oximetry", "%", "%");
            // FHIR's core oxygen saturation profile also requires LOINC 2708-6 alongside the pulse oximetry code.
            if (Has(vitals.Spo2))
                ((JsonArray)signs[^1]["code"]!["coding"]!).Add(new JsonObject { ["system"] = Loinc, ["code"] = "2708-6", ["display"] = "Oxygen saturation in Arterial blood" });
            if (signs.Count > 0)
                bundle.Section("Vital Signs", null, null, signs, null);

            var body = new List<JsonObject>();
            AddQuantity(bundle, body, "ObservationBodyMeasurement", "vital-signs", vitals.HeightCm, "8302-2", "Body height", "cm", "cm");
            AddQuantity(bundle, body, "ObservationBodyMeasurement", "vital-signs", vitals.WeightKg, "29463-7", "Body weight", "kg", "kg");
            AddQuantity(bundle, body, "ObservationBodyMeasurement", "vital-signs", vitals.Bmi, "39156-5", "Body mass index (BMI) [Ratio]", "kg/m2", "kg/m2");
            if (body.Count > 0)
                bundle.Section("Body Measurement", null, null, body, null);

            if (context.Print != null && (signs.Count > 0 || body.Count > 0))
            {
                var pdf = Pdf(context, "Wellness Record", new[] { new AbdmPdfSection("Vital signs and body measurements", VitalLines(vitals)) });
                bundle.Section("Document Reference", null, null, new List<JsonObject> { bundle.Add(PdfReference(bundle, "Wellness Record", pdf)) }, null);
            }
            return bundle.Build();
        }

        public static JsonObject OPConsultation(FhirContext context, FhirConsultation consultation)
        {
            var bundle = new Builder(context, "OPConsultRecord", "371530004", "Clinical consultation report", "OP Consultation");
            var encounter = Resource("Encounter", "Encounter");
            encounter["identifier"] = new JsonArray(Identifier(OurSystem + "visit", context.Reference));
            encounter["status"] = "finished";
            encounter["class"] = new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/v3-ActCode", ["code"] = "AMB", ["display"] = "ambulatory" };
            encounter["subject"] = bundle.PatientReference();
            encounter["period"] = new JsonObject { ["start"] = Instant(context.WhenUtc) };
            bundle.SetEncounter(bundle.Add(encounter));

            if (!string.IsNullOrWhiteSpace(consultation.ChiefComplaint))
                bundle.Section("Chief complaints", "422843007", "Chief complaint section",
                    new List<JsonObject> { bundle.Add(Condition(bundle, consultation.ChiefComplaint!, null, null)) }, null);

            var history = new List<JsonObject>();
            if (!string.IsNullOrWhiteSpace(consultation.History))
                history.Add(bundle.Add(Condition(bundle, consultation.History!, null, null)));
            if (!string.IsNullOrWhiteSpace(consultation.Diagnosis))
                history.Add(bundle.Add(Condition(bundle, consultation.Diagnosis!, null, null)));
            bundle.Section("Medical history", "371529009", "History and physical report", history, null);

            if (!string.IsNullOrWhiteSpace(consultation.Examination))
            {
                var exam = Resource("Observation", "Observation");
                exam["status"] = "final";
                exam["code"] = Concept(Snomed, "5880005", "Physical examination procedure");
                exam["subject"] = bundle.PatientReference();
                exam["effectiveDateTime"] = Instant(context.WhenUtc);
                exam["performer"] = new JsonArray(bundle.AuthorReference());
                exam["valueString"] = consultation.Examination!.Trim();
                bundle.Section("Physical examination", "425044008", "Physical exam section", new List<JsonObject> { bundle.Add(exam) }, null);
            }

            var medicines = consultation.Medicines.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(m => bundle.Add(MedicationRequest(bundle, m))).ToList();
            bundle.Section("Medications", "721912009", "Medication summary document", medicines, null);

            if (consultation.FollowUpDate != null)
            {
                var followUp = Resource("Appointment", "Appointment");
                followUp["status"] = "proposed";
                Put(followUp, "description", consultation.FollowUpNotes ?? "Follow-up visit");
                followUp["start"] = Instant(consultation.FollowUpDate.Value);
                followUp["end"] = Instant(consultation.FollowUpDate.Value.AddMinutes(15));
                followUp["participant"] = new JsonArray(
                    new JsonObject { ["actor"] = bundle.PatientReference(), ["status"] = "needs-action" },
                    new JsonObject { ["actor"] = bundle.AuthorReference(), ["status"] = "needs-action" });
                bundle.Section("Follow up", "390906007", "Follow-up encounter", new List<JsonObject> { bundle.Add(followUp) }, null);
            }

            // A consultation with nothing clinical in it is not a record.
            if (!bundle.HasSections)
                return bundle.Build();

            if (context.Print != null)
            {
                var pdf = Pdf(context, "OP Consultation", new[]
                {
                    new AbdmPdfSection("Chief complaints", Lines(consultation.ChiefComplaint)),
                    new AbdmPdfSection("History", Lines(consultation.History)),
                    new AbdmPdfSection("Examination", Lines(consultation.Examination)),
                    new AbdmPdfSection("Diagnosis", Lines(consultation.Diagnosis)),
                    new AbdmPdfSection("Medicines", consultation.Medicines.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(MedicineLine).ToList()),
                    new AbdmPdfSection("Advice", Lines(consultation.Advice)),
                    new AbdmPdfSection("Follow-up", Lines(JoinWords(consultation.FollowUpDate?.ToString("dd MMM yyyy", CultureInfo.InvariantCulture), consultation.FollowUpNotes)))
                });
                bundle.Section("Document Reference", "371530004", "Clinical consultation report", new List<JsonObject> { bundle.Add(PdfReference(bundle, "OP Consultation", pdf)) }, null);
            }
            return bundle.Build();
        }

        public static JsonObject ImmunizationRecord(FhirContext context, IEnumerable<FhirVaccine> vaccines)
        {
            var bundle = new Builder(context, "ImmunizationRecord", "41000179103", "Immunization record", "Immunization Record");
            var given = vaccines.Where(v => !string.IsNullOrWhiteSpace(v.Name)).ToList();
            var entries = new List<JsonObject>();
            foreach (var vaccine in given)
            {
                var immunization = Resource("Immunization", "Immunization");
                immunization["status"] = ImmunizationStatus(vaccine.Status);
                immunization["vaccineCode"] = new JsonObject { ["text"] = vaccine.Name.Trim() };
                immunization["patient"] = bundle.PatientReference();
                immunization["occurrenceDateTime"] = Instant(vaccine.Date ?? context.WhenUtc);
                immunization["primarySource"] = true;
                immunization["performer"] = new JsonArray(new JsonObject { ["actor"] = bundle.AuthorReference() });
                if (vaccine.DoseNumber is > 0)
                    immunization["protocolApplied"] = new JsonArray(new JsonObject { ["doseNumberPositiveInt"] = vaccine.DoseNumber.Value });
                if (!string.IsNullOrWhiteSpace(vaccine.Status))
                    immunization["note"] = new JsonArray(new JsonObject { ["text"] = $"Recorded as: {vaccine.Status!.Trim()}" });
                entries.Add(bundle.Add(immunization));
            }
            if (entries.Count > 0 && context.Print != null)
            {
                var pdf = Pdf(context, "Immunization Record", new[] { new AbdmPdfSection("Vaccines", given.Select(VaccineLine).ToList()) });
                entries.Add(bundle.Add(PdfReference(bundle, "Immunization Record", pdf)));
            }
            bundle.Section("Immunization record", "41000179103", "Immunization record", entries, null);
            return bundle.Build();
        }

        /// <summary>Documents held as files (uploads, scans) about this visit. Each travels as-is in a DocumentReference.</summary>
        public static JsonObject HealthDocument(FhirContext context, IEnumerable<FhirFile> files)
        {
            var bundle = new Builder(context, "HealthDocumentRecord", "419891008", "Record artifact", "Health Document");
            var entries = files.Where(f => f.Data.Length > 0)
                .Select(f => bundle.Add(DocumentReference(bundle, f.Title, f.ContentType, f.Data, f.CreatedUtc ?? context.WhenUtc, f.Title)))
                .ToList();
            bundle.Section("Health Document", "419891008", "Record artifact", entries, null);
            return bundle.Build();
        }

        /// <summary>The bill for the visit or admission. Invoice and its ChargeItems; amounts in INR.</summary>
        public static JsonObject Invoice(FhirContext context, FhirInvoice invoice)
        {
            var bundle = new Builder(context, "InvoiceRecord", null, null, "Invoice Record");
            var lines = invoice.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Name)).ToList();
            if (lines.Count == 0)
                return bundle.Build();

            var lineItems = new JsonArray();
            var sequence = 1;
            foreach (var line in lines)
            {
                var charge = Resource("ChargeItem", "ChargeItem");
                charge["status"] = "billed";
                var (code, display) = BillingCode(line.Category);
                charge["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = BillingCodes, ["code"] = code, ["display"] = display }), ["text"] = line.Name.Trim() };
                charge["subject"] = bundle.PatientReference();
                charge["occurrenceDateTime"] = Instant(context.WhenUtc);
                charge["performer"] = new JsonArray(new JsonObject { ["actor"] = bundle.AuthorReference() });
                charge["quantity"] = new JsonObject { ["value"] = line.Quantity <= 0 ? 1 : line.Quantity };
                charge["productCodeableConcept"] = new JsonObject { ["text"] = line.Name.Trim() };
                bundle.Add(charge);

                var components = new JsonArray(PriceComponent("base", "01", "Rate", line.Rate * (line.Quantity <= 0 ? 1 : line.Quantity)));
                if (line.Discount > 0) components.Add(PriceComponent("discount", "02", "Discount", line.Discount));
                if (line.Cgst > 0) components.Add(PriceComponent("tax", "03", "CGST", line.Cgst));
                if (line.Sgst > 0) components.Add(PriceComponent("tax", "04", "SGST", line.Sgst));
                // NRCeS's price components have no IGST code (00-04 only); the binding is extensible, so it goes as text.
                if (line.Igst > 0) components.Add(PriceComponent("tax", null, "IGST", line.Igst));
                lineItems.Add(new JsonObject { ["sequence"] = sequence++, ["chargeItemReference"] = bundle.ReferenceTo(charge), ["priceComponent"] = components });
            }

            var resource = Resource("Invoice", "Invoice");
            resource["identifier"] = new JsonArray(Identifier(OurSystem + "invoice", invoice.Number));
            resource["status"] = "issued";
            var (kindCode, kindDisplay) = InvoiceKind(invoice.Kind);
            resource["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = BillingCodes, ["code"] = kindCode, ["display"] = kindDisplay }) };
            resource["subject"] = bundle.PatientReference();
            resource["date"] = Instant(context.WhenUtc);
            resource["participant"] = new JsonArray(new JsonObject { ["actor"] = bundle.AuthorReference() });
            resource["issuer"] = bundle.FacilityReference();
            resource["lineItem"] = lineItems;
            resource["totalNet"] = Money(invoice.Net);
            resource["totalGross"] = Money(invoice.Gross);
            bundle.Section("Invoice details", null, null, new List<JsonObject> { bundle.Add(resource) }, null);
            return bundle.Build();
        }

        // ---- checks --------------------------------------------------------------------------

        /// <summary>False for a bundle whose Composition has no section: there is nothing in it to send.</summary>
        public static bool HasContent(JsonObject bundle) =>
            bundle["entry"] is JsonArray { Count: > 0 } entries && entries[0]?["resource"]?["section"] is JsonArray { Count: > 0 };

        /// <summary>Every reference in the bundle that does not point at one of its own entries.
        /// Empty means the bundle stands on its own, which is what a document bundle must do.</summary>
        public static IReadOnlyList<string> UnresolvedReferences(JsonObject bundle)
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            if (bundle["entry"] is JsonArray entries)
            {
                foreach (var entry in entries)
                {
                    var url = entry?["fullUrl"]?.GetValue<string>();
                    if (url != null) known.Add(url);
                }
            }
            var missing = new List<string>();
            CollectReferences(bundle, known, missing);
            return missing;
        }

        private static void CollectReferences(JsonNode? node, HashSet<string> known, List<string> missing)
        {
            if (node is JsonObject obj)
            {
                foreach (var pair in obj)
                {
                    if (pair.Key == "reference" && pair.Value is JsonValue value && value.TryGetValue<string>(out var reference))
                    {
                        if (!known.Contains(reference)) missing.Add(reference);
                    }
                    else
                        CollectReferences(pair.Value, known, missing);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var item in array)
                    CollectReferences(item, known, missing);
            }
        }

        // ---- resources -----------------------------------------------------------------------

        private static JsonObject MedicationRequest(Builder bundle, FhirMedicine medicine)
        {
            var request = Resource("MedicationRequest", "MedicationRequest");
            request["status"] = "active";
            request["intent"] = "order";
            request["medicationCodeableConcept"] = new JsonObject { ["text"] = medicine.Name!.Trim() };
            request["subject"] = bundle.PatientReference();
            request["authoredOn"] = Instant(bundle.Context.WhenUtc);
            request["requester"] = bundle.AuthorReference();
            var dosage = new JsonObject();
            Put(dosage, "text", JoinWords(medicine.Dosage, medicine.Frequency, medicine.Duration, medicine.Instructions));
            if (!string.IsNullOrWhiteSpace(medicine.Route))
                dosage["route"] = new JsonObject { ["text"] = medicine.Route!.Trim() };
            if (dosage.Count > 0)
                request["dosageInstruction"] = new JsonArray(dosage);
            return request;
        }

        private static JsonObject Condition(Builder bundle, string text, string? icd10Code, string? icd10Name)
        {
            var condition = Resource("Condition", "Condition");
            condition["clinicalStatus"] = Concept("http://terminology.hl7.org/CodeSystem/condition-clinical", "active", "Active");
            var code = new JsonObject { ["text"] = text.Trim() };
            if (!string.IsNullOrWhiteSpace(icd10Code))
            {
                var coding = new JsonObject { ["system"] = "http://hl7.org/fhir/sid/icd-10", ["code"] = icd10Code!.Trim() };
                Put(coding, "display", icd10Name);
                code["coding"] = new JsonArray(coding);
            }
            condition["code"] = code;
            condition["subject"] = bundle.PatientReference();
            return condition;
        }

        private static JsonObject Observation(Builder bundle, string profile, string category, string loincCode, string display)
        {
            var observation = Resource("Observation", profile);
            observation["status"] = "final";
            observation["category"] = new JsonArray(Concept("http://terminology.hl7.org/CodeSystem/observation-category", category, "Vital Signs"));
            observation["code"] = Concept(Loinc, loincCode, display);
            observation["subject"] = bundle.PatientReference();
            observation["effectiveDateTime"] = Instant(bundle.Context.WhenUtc);
            observation["performer"] = new JsonArray(bundle.AuthorReference());
            return observation;
        }

        private static void AddQuantity(Builder bundle, List<JsonObject> into, string profile, string category, decimal? value, string loincCode, string display, string unit, string ucumCode)
        {
            if (!Has(value))
                return;
            var observation = Observation(bundle, profile, category, loincCode, display);
            observation["valueQuantity"] = Quantity(value!.Value, unit, ucumCode);
            into.Add(bundle.Add(observation));
        }

        // ---- the PDF copy --------------------------------------------------------------------

        private const string BillingCodes = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-billing-codes";
        private const string PriceComponents = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-price-components";

        /// <summary>The identity block every printed record opens with (NHA M2 workbook, share case note 1).</summary>
        public static IReadOnlyList<(string Label, string? Value)> Identity(FhirContext context)
        {
            var print = context.Print;
            return new (string, string?)[]
            {
                ("Patient", context.Patient.Name),
                ("Age", print?.Age),
                ("Gender", FhirGender(context.Patient.Gender) is var g && g != "unknown" ? char.ToUpperInvariant(g[0]) + g[1..] : null),
                ("Mobile", print?.Mobile),
                ("ABHA number", context.Patient.AbhaNumber),
                ("ABHA address", context.Patient.AbhaAddress),
                ("Patient ID", context.Patient.PatientId),
                ("Doctor", JoinWords(context.Author.Name, print?.DoctorQualification)),
                ("Speciality", print?.DoctorSpeciality),
                ("Registration no.", context.Author.RegistrationNumber),
                ("Date", context.WhenUtc.AddHours(5.5).ToString("dd MMM yyyy, hh:mm tt", CultureInfo.InvariantCulture) + " IST")
            };
        }

        private static byte[] Pdf(FhirContext context, string title, IEnumerable<AbdmPdfSection> sections) =>
            AbdmPdf.Render(new AbdmPdfDocument(context.Facility.Name, title, Identity(context), sections.ToList()));

        private static IReadOnlyList<string> Lines(string? text) =>
            string.IsNullOrWhiteSpace(text) ? Array.Empty<string>() : new[] { text!.Trim() };

        private static string MedicineLine(FhirMedicine m) =>
            JoinWords(m.Name, m.Dosage, m.Frequency, m.Duration, m.Route, m.Instructions) ?? string.Empty;

        private static string VaccineLine(FhirVaccine v) =>
            JoinWords(v.Name, v.DoseNumber is > 0 ? $"dose {v.DoseNumber}" : null, v.Status,
                v.Date?.ToString("dd MMM yyyy", CultureInfo.InvariantCulture),
                v.NextDue == null ? null : "next due " + v.NextDue.Value.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)) ?? string.Empty;

        private static List<string> VitalLines(FhirVitals v)
        {
            var lines = new List<string>();
            if (Has(v.Systolic) && Has(v.Diastolic)) lines.Add($"Blood pressure: {v.Systolic:0.#}/{v.Diastolic:0.#} mmHg");
            if (Has(v.Pulse)) lines.Add($"Pulse: {v.Pulse:0.#} /min");
            if (Has(v.RespiratoryRate)) lines.Add($"Respiratory rate: {v.RespiratoryRate:0.#} /min");
            if (Has(v.TempC)) lines.Add($"Temperature: {v.TempC:0.#} C");
            if (Has(v.Spo2)) lines.Add($"SpO2: {v.Spo2:0.#} %");
            if (Has(v.HeightCm)) lines.Add($"Height: {v.HeightCm:0.#} cm");
            if (Has(v.WeightKg)) lines.Add($"Weight: {v.WeightKg:0.#} kg");
            if (Has(v.Bmi)) lines.Add($"BMI: {v.Bmi:0.#}");
            return lines;
        }

        private static JsonObject PdfReference(Builder bundle, string typeText, byte[] pdf) =>
            DocumentReference(bundle, typeText, "application/pdf", pdf, bundle.Context.WhenUtc, typeText);

        private static JsonObject DocumentReference(Builder bundle, string typeText, string contentType, byte[] data, DateTime createdUtc, string title)
        {
            var reference = Resource("DocumentReference", "DocumentReference");
            reference["status"] = "current";
            reference["docStatus"] = "final";
            reference["type"] = new JsonObject { ["text"] = typeText };
            reference["subject"] = bundle.PatientReference();
            reference["date"] = Instant(createdUtc);
            reference["author"] = new JsonArray(bundle.AuthorReference());
            reference["content"] = new JsonArray(new JsonObject
            {
                ["attachment"] = new JsonObject
                {
                    ["contentType"] = contentType,
                    ["language"] = "en-IN",
                    ["data"] = Convert.ToBase64String(data),
                    ["title"] = title,
                    ["creation"] = Instant(createdUtc)
                }
            });
            return reference;
        }

        private static JsonObject Binary(byte[] pdf) => new()
        {
            ["resourceType"] = "Binary",
            ["id"] = Guid.NewGuid().ToString(),
            ["meta"] = new JsonObject { ["profile"] = new JsonArray(Nrces + "Binary") },
            ["contentType"] = "application/pdf",
            ["data"] = Convert.ToBase64String(pdf)
        };

        private static string ImmunizationStatus(string? status) => (status ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "not-done" or "not done" or "notdone" or "declined" or "refused" or "skipped" => "not-done",
            _ => "completed"
        };

        private static (string Code, string Display) InvoiceKind(string? kind) => (kind ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "IPD" => ("02", "IPD"),
            "PHARMACY" => ("01", "Pharmacy"),
            "CONSULTATION" => ("00", "Consultation"),
            _ => ("03", "OPD")
        };

        /// <summary>ChargeItem code from our charge category. Only codes we have seen in the NRCeS package are used;
        /// anything else is "Others".</summary>
        private static (string Code, string Display) BillingCode(string? category)
        {
            var c = (category ?? string.Empty).Trim().ToUpperInvariant();
            if (c.Contains("CONSULT")) return ("00", "Consultation");
            if (c.Contains("PHARM") || c.Contains("MEDIC") || c.Contains("DRUG")) return ("05", "Medicines");
            return ("99", "Others");
        }

        private static JsonObject PriceComponent(string type, string? code, string display, decimal amount) => new()
        {
            ["type"] = type,
            ["code"] = code == null
                ? new JsonObject { ["text"] = display }
                : new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = PriceComponents, ["code"] = code, ["display"] = display }) },
            ["amount"] = Money(amount)
        };

        private static JsonObject Money(decimal amount) => new() { ["value"] = decimal.Round(amount, 2), ["currency"] = "INR" };

        // ---- small pieces --------------------------------------------------------------------

        private static bool Has(decimal? value) => value != null && value.Value > 0;

        private static JsonObject Resource(string type, string profile) => new()
        {
            ["resourceType"] = type,
            ["id"] = Guid.NewGuid().ToString(),
            ["meta"] = new JsonObject { ["profile"] = new JsonArray(Nrces + profile) }
        };

        private static JsonObject Concept(string system, string code, string display) => new()
        {
            ["coding"] = new JsonArray(new JsonObject { ["system"] = system, ["code"] = code, ["display"] = display }),
            ["text"] = display
        };

        private static JsonObject Quantity(decimal value, string unit, string ucumCode) => new()
        {
            ["value"] = value,
            ["unit"] = unit,
            ["system"] = Ucum,
            ["code"] = ucumCode
        };

        private static JsonObject Identifier(string system, string value) => new() { ["system"] = system, ["value"] = value };

        private static JsonObject TypedIdentifier(string system, string value, string typeText, params (string System, string Code, string Display)[] types)
        {
            var codings = new JsonArray();
            foreach (var t in types)
                codings.Add(new JsonObject { ["system"] = t.System, ["code"] = t.Code, ["display"] = t.Display });
            return new JsonObject { ["type"] = new JsonObject { ["coding"] = codings, ["text"] = typeText }, ["system"] = system, ["value"] = value };
        }

        private static string Instant(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static void Put(JsonObject target, string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                target[name] = value.Trim();
        }

        private static string? JoinWords(params string?[] parts)
        {
            var kept = parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToList();
            return kept.Count == 0 ? null : string.Join(", ", kept);
        }

        private static string? JoinText(params (string Label, string? Text)[] parts)
        {
            var kept = parts.Where(p => !string.IsNullOrWhiteSpace(p.Text)).Select(p => $"{p.Label}: {p.Text!.Trim()}").ToList();
            return kept.Count == 0 ? null : string.Join("\n", kept);
        }

        private static JsonObject Narrative(string text) => new()
        {
            ["status"] = "generated",
            ["div"] = "<div xmlns=\"http://www.w3.org/1999/xhtml\">" + WebUtility.HtmlEncode(text).Replace("\n", "<br/>") + "</div>"
        };

        private static string FhirGender(string? value) => AbdmCareContextRules.GenderCode(value) switch
        {
            "M" => "male",
            "F" => "female",
            "O" => "other",
            _ => "unknown"
        };

        /// <summary>Holds the bundle while it is put together: the Composition, the three people
        /// and places every record names, and each resource added along the way.</summary>
        private sealed class Builder
        {
            private readonly List<JsonObject> _resources = new();
            private readonly JsonArray _sections = new();
            private readonly JsonObject _composition;
            private readonly JsonObject _patient;
            private readonly JsonObject _author;
            private readonly JsonObject _facility;

            public FhirContext Context { get; }

            public Builder(FhirContext context, string compositionProfile, string? typeCode, string? typeDisplay, string title)
            {
                Context = context;

                _patient = Resource("Patient", "Patient");
                var identifiers = new JsonArray(new JsonObject
                {
                    ["type"] = Concept("http://terminology.hl7.org/CodeSystem/v2-0203", "MR", "Medical record number"),
                    ["system"] = OurSystem + "patient",
                    ["value"] = context.Patient.PatientId
                });
                // NRCeS requires identifier.type. Its own code system has HIN (ABHA number) and ABHA (ABHA address); the
                // package's examples type the ABHA number as v2-0203 MR instead. Receivers are unconfirmed, so the ABHA
                // number carries both codes (abdm-fhir skill, design.md "The example may use a shape the profile merely permits").
                if (!string.IsNullOrWhiteSpace(context.Patient.AbhaNumber))
                    identifiers.Add(TypedIdentifier("https://healthid.ndhm.gov.in/health-number", context.Patient.AbhaNumber!.Trim(), "ABHA number",
                        (NdhmIdentifierType, "HIN", "Health ID issued by NDHM"), ("http://terminology.hl7.org/CodeSystem/v2-0203", "MR", "Medical record number")));
                if (!string.IsNullOrWhiteSpace(context.Patient.AbhaAddress))
                    identifiers.Add(TypedIdentifier("https://healthid.ndhm.gov.in/phr-address", context.Patient.AbhaAddress!.Trim(), "ABHA address",
                        (NdhmIdentifierType, "ABHA", "Ayushman Bharat Health Account (ABHA) ID")));
                _patient["identifier"] = identifiers;
                _patient["name"] = new JsonArray(new JsonObject { ["text"] = DisplayName(context.Patient.Name, context.Patient.PatientId) });
                _patient["gender"] = FhirGender(context.Patient.Gender);
                if (context.Patient.BirthDate != null)
                    _patient["birthDate"] = context.Patient.BirthDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                else if (context.Patient.BirthYear is > 1900 and < 3000)
                    _patient["birthDate"] = context.Patient.BirthYear.Value.ToString(CultureInfo.InvariantCulture);

                _author = Resource("Practitioner", "Practitioner");
                if (!string.IsNullOrWhiteSpace(context.Author.RegistrationNumber))
                    _author["identifier"] = new JsonArray(new JsonObject
                    {
                        ["type"] = Concept("http://terminology.hl7.org/CodeSystem/v2-0203", "MD", "Medical License number"),
                        ["system"] = "https://doctor.ndhm.gov.in",
                        ["value"] = context.Author.RegistrationNumber!.Trim()
                    });
                _author["name"] = new JsonArray(new JsonObject { ["text"] = DisplayName(context.Author.Name, "Treating doctor") });

                _facility = Resource("Organization", "Organization");
                if (!string.IsNullOrWhiteSpace(context.Facility.HipId))
                    _facility["identifier"] = new JsonArray(new JsonObject
                    {
                        ["type"] = Concept("http://terminology.hl7.org/CodeSystem/v2-0203", "PRN", "Provider number"),
                        ["system"] = "https://facility.ndhm.gov.in",
                        ["value"] = context.Facility.HipId!.Trim()
                    });
                _facility["name"] = context.Facility.Name;
                var place = new JsonObject();
                if (!string.IsNullOrWhiteSpace(context.Facility.Line))
                    place["line"] = new JsonArray(context.Facility.Line!.Trim());
                if (!string.IsNullOrWhiteSpace(context.Facility.City))
                    place["city"] = context.Facility.City!.Trim();
                if (!string.IsNullOrWhiteSpace(context.Facility.State))
                    place["state"] = context.Facility.State!.Trim();
                if (!string.IsNullOrWhiteSpace(context.Facility.Pincode))
                    place["postalCode"] = context.Facility.Pincode!.Trim();
                if (place.Count > 0)
                {
                    place["country"] = "IN";
                    _facility["address"] = new JsonArray(place);
                }
                if (!string.IsNullOrWhiteSpace(context.Facility.Phone))
                    _facility["telecom"] = new JsonArray(new JsonObject { ["system"] = "phone", ["value"] = context.Facility.Phone!.Trim(), ["use"] = "work" });

                _composition = Resource("Composition", compositionProfile);
                _composition["language"] = "en-IN";
                _composition["text"] = Narrative($"{title} for {DisplayName(context.Patient.Name, context.Patient.PatientId)}");
                _composition["identifier"] = Identifier(OurSystem + "care-context", context.Reference);
                _composition["status"] = "final";
                _composition["type"] = typeCode == null
                    ? new JsonObject { ["text"] = title }
                    : Concept(Snomed, typeCode, typeDisplay!);
                _composition["subject"] = PatientReference();
                _composition["date"] = Instant(context.WhenUtc);
                _composition["author"] = new JsonArray(AuthorReference());
                _composition["title"] = title;
                _composition["custodian"] = FacilityReference();
            }

            public JsonObject PatientReference() => Reference(_patient, DisplayName(Context.Patient.Name, Context.Patient.PatientId));
            public JsonObject AuthorReference() => Reference(_author, DisplayName(Context.Author.Name, "Treating doctor"));
            public JsonObject FacilityReference() => Reference(_facility, Context.Facility.Name);
            public JsonObject ReferenceTo(JsonObject resource) => Reference(resource, null);
            public void SetEncounter(JsonObject encounter) => _composition["encounter"] = Reference(encounter, null);
            public bool HasSections => _sections.Count > 0;

            /// <summary>Adds a resource to the bundle and hands it back, so it can be put in a section.</summary>
            public JsonObject Add(JsonObject resource)
            {
                _resources.Add(resource);
                return resource;
            }

            public void Section(string title, string? code, string? display, List<JsonObject> entries, string? narrative)
            {
                if (entries.Count == 0)
                    return;
                var section = new JsonObject { ["title"] = title };
                if (code != null)
                    section["code"] = Concept(Snomed, code, display!);
                if (!string.IsNullOrWhiteSpace(narrative))
                    section["text"] = Narrative(narrative!);
                var references = new JsonArray();
                // Section entries carry their type: PrescriptionRecord and DiagnosticReportRecord slice on Reference.type.
                foreach (var entry in entries)
                {
                    var reference = Reference(entry, null);
                    reference["type"] = entry["resourceType"]!.GetValue<string>();
                    references.Add(reference);
                }
                section["entry"] = references;
                _sections.Add(section);
            }

            public JsonObject Build()
            {
                // FHIR has no empty arrays: a record with nothing to say is not built at all (see HasContent).
                if (_sections.Count > 0)
                    _composition["section"] = _sections;
                var now = Instant(DateTime.UtcNow);
                var id = Guid.NewGuid().ToString();
                var entries = new JsonArray();
                foreach (var resource in new[] { _composition, _patient, _author, _facility }.Concat(_resources))
                    entries.Add(new JsonObject { ["fullUrl"] = FullUrl(resource), ["resource"] = resource });
                return new JsonObject
                {
                    ["resourceType"] = "Bundle",
                    ["id"] = id,
                    ["meta"] = new JsonObject
                    {
                        ["versionId"] = "1",
                        ["lastUpdated"] = now,
                        ["profile"] = new JsonArray(Nrces + "DocumentBundle"),
                        ["security"] = new JsonArray(new JsonObject
                        {
                            ["system"] = "http://terminology.hl7.org/CodeSystem/v3-Confidentiality",
                            ["code"] = "V",
                            ["display"] = "very restricted"
                        })
                    },
                    ["identifier"] = Identifier(OurSystem + "bundle", id),
                    ["type"] = "document",
                    ["timestamp"] = now,
                    ["entry"] = entries
                };
            }

            private static string FullUrl(JsonObject resource) => "urn:uuid:" + resource["id"]!.GetValue<string>();

            private static JsonObject Reference(JsonObject resource, string? display)
            {
                var reference = new JsonObject { ["reference"] = FullUrl(resource) };
                Put(reference, "display", display);
                return reference;
            }

            private static string DisplayName(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
        }
    }
}
