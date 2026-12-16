# NHCX integration plan (provider side)

Cashless insurance claims from 1HMS through the National Health Claims Exchange: policy search, eligibility, the
insurer's package master, pre-authorisation, queries, claim, reprocess and payment, for private insurers and PMJAY.
Built with NHA's `nhcx-full` skill, version 1.17.2 (NHCX package commit 66fba99, checksums verified). Plan files
are in `nhcx-plan/`; the screens are drawn on the "1HMS Claims (NHCX) screens" design canvas.

**Where it stands (14 Dec 2026):** phases 1 to 5 done on `feature/nhcx`, 5 of 11 phases (45 %).

## Decisions

The 18 desk questions of the skill (L1.A) were answered by the integrator on 14 Dec 2026 and are recorded in
`nhcx-plan/plan.json` with his choice quoted. He took the recommended answer on all 18:

| Question | Answer |
|---|---|
| Walk-in claims (`claim.registrationRequired`) | allowed: a claim may start on an ABHA, mobile or card number, and the patient is linked later |
| Member id at the start (`claim.captureMemberId`) | offered beside ABHA and mobile |
| Package list fetch (`plan.trigger`) | automatic once the validation answers in force, reusing a ready list of the same policy and payer |
| Package list refresh (`plan.refresh`) | only by the desk ("Fetch again") |
| Package list reuse (`plan.scope`) | once per payer and policy, shared by every case on it |
| Package list fields (`plan.fields`) | everything in F5, with the extra detail under "More" |
| Coverage benefits check (`preauth.benefitsFirst`) | offered, never blocking |
| Authorisation requirements check (`preauth.authRequirementsFirst`) | offered, never blocking |
| Pre-authorisation before admission (`preauth.admission`) | allowed; the admission is linked on the Claim tab, found by ABHA |
| Auto-withdraw (`preauth.autoCancelHours`) | 72 hours after approval with no admission linked |
| Additional documents (`documents.additional`) | allowed |
| Aadhaar (`documents.aadhaar`) | sent only where the payer wants it |
| Biometric check (`verification.biometric`) | only where the payer requires it |
| Admission needed for a claim (`claim.admissionRequired`) | always |
| Discharge intimation (`claim.dischargeIntimation`) | not sent |
| Two-step discharge and claim (`claim.dischargeStep`) | follows each payer's setting |
| Payer replies (`responses.check`) | the case checks every 60 seconds while something is with the payer; Refresh stays |
| Payer letters (`payer.letters`) | all: the approval letter and every attachment on a reply or query |

Also settled by the integrator: the claims settings live under Claims, not the 1HMS Settings rail; every screen is
plain and usable by anyone, with no AI logo or imagery.

## Phase 3 choices

- Payer configuration (D33) is kept per hospital, since 1HMS is multi-tenant: each hospital gets its own GOV and PVT default rows
  on first use, and payer rows hold only what differs. The participant master (D32) is shared, as the registry is one list.
- The HFR id comes from the ABDM facility record (AbdmFacility.HipId) when there is one, read-only; otherwise it is typed.
- Changes need the `admin_panel` permission; the billing desk sees the screens read-only. The encryption key and the registry
  record belong to the server's participant, so only the hospital using that participant code may rotate keys or register the
  endpoint.
- Keys rotate only when `Nhcx:Participant:PrivateKey` is an `@file` reference; staged and previous keys live in
  `Nhcx:KeyStore:Dir` (else the active key file's folder), never in the database or the repository.
- The rail's Claims entry opens the settings until the claims list arrives in phase 4.
- The other desk choices drawn on the design (plan fetching, auto-withdraw, biometric, polling), since answered (see Decisions),
  are added with the phases that use them.

## Phase 4 choices

- A case is keyed in URLs by its `ExternalId` (a GUID), never its row number.
- The patient on a case is the patient register's `RegistrationId`; the desk picks the patient by UHID, and the ABHA number
  comes from the registration, else a linked ABHA account.
- The claim list and the claim dashboard are one page for now (the list with its quick tabs); the dashboard tiles and charts
  come later.
- The case page shows only the Overview tab; each later tab appears with its phase, and no next action points at a tab that
  is not built yet.
- After a validation in force, the insurance plan fetch (A3) is added in phase 5; the case notes where it goes.
- Polling the ledger when a case is opened (A10 to A13) waits for its phase; until then the case page has a Refresh button and
  the policy-check wait re-reads the case every 4 seconds.

## Phase 9 choices

- A notice that reports money that moved is posted to the stay's bill through 1HMS's own payment handler (`AddPaymentEventRequestModel`,
  the same path as the billing screen), as a `PAYMENT` with mode `INSURANCE` and the UTR as its transaction id, on the linked
  admission's encounter, else the patient's newest open encounter. The handler's own rules apply: it refuses an amount above
  what is due, and that refusal shows on the notice as "Not posted to the bill" with its reason.
- Never money twice: a row already posted keeps its receipt. "Post to bill again" only refreshes the UTR on it; if the amount
  changed, it is refused with a note to correct the receipt on the billing screen. This is stricter than D21, which would edit
  the posted record; editing an allocated receipt from here risked the bill's allocations.
- A `paid` notice with no UTR (the initiation) is recorded and acknowledged but not posted; the clearing notice completes the
  same row. The workflow-id lookup gained a lenient form, so an adapter with no `payment_ack` echoes the notice's own workflow;
  the same fix lets a phase 7 reply fall back to the request's workflow when an insurer row defines no reply workflow.

## Phase 8 choices

- The Claim tab opens once the pre-authorisation is approved, part-approved or queried. Top to bottom: the Discharge stage proof of
  presence (where needed), the claim card once something has been sent, the admission link, the discharge, the claim's documents
  and forms, then the claim card while nothing has been sent.
- Admission matching is by the ABHA number's digits among the facility's stays. The spec lists current stays only; this also lists
  stays that ended in the last 30 days (marked "discharged"), because a claim is filed after the patient has left and an unlinked
  case would otherwise be stuck. The link is always the desk's click; linking hands a pre-admission proof of presence to the patient.
- The discharge stage follows the insurer row (`DischargeStep`, on for both defaults), with `Nhcx:ClaimDischargeStep`
  (`where-payer-requires`, `always`, `never`) as the environment's override.
- The documents and forms routes now take the leg (`{id}/preauth/...` or `{id}/claim/...`); the pre-authorisation's URLs are
  unchanged. The claim's named documents always start with the discharge summary (`HDS`), which cannot be taken off the list. The
  claim carries all of its own stage's documents; a query answer carries only what is new.
- A LAMA or DAMA discharge before or during surgery claims the insurer's single procedure (`LM100` on both defaults) for the days
  admitted, at the plan's rate. NHA still flags the per-day reading as one to confirm with the payer before go-live.
- Not in this phase: "Ask where it stands" on the claim, reprocess and balance release (A6 claim kinds), and "From records".

## Phase 7 choices

- The insurer's questions, notices and notes are on the case's Messages tab, one card per leg, newest first, with open questions
  unfolded. A notice is acknowledged the moment it arrives; the tab only offers to send it again after a failure.
- A reply can carry text, documents already on the case, new files (filed on the case at the queried leg's stage first) and notes
  on individual items. The reply goes back on the insurer's own thread as `response.complete` on `v1/communication/on_request`,
  under the configured reply workflow (`communication_preauth` 19, `communication_claim` 161), else the request's own workflow id.
- Matching reads the insurer's own number first, then what the request points at. Where the request points at a Claim inside its
  own bundle, that Claim's identifiers name the case too; NHA's generic example names the case only that way.
- The generic reply also carries every entry the echoed request references, lifted from the insurer's own bundle, so no reference
  in it dangles. PMJAY's reply follows its CommunicationOnRequestDocument shape and echoes no case resources.
- "From records" is still postponed, as in phase 6.

## Phase 6 choices (part 3)

- Beneficiary verification sits at the top of the Pre-authorisation tab. It is shown where the insurer needs proof of presence
  (the government adapter, or a plan asking for the Aadhaar proof `ADN`), and elsewhere only once the desk has used it on a case.
  All three methods are built: fingerprint and iris through the RD service on the desk machine (or a pasted PID block), and face
  through a QR code the patient scans with the ABHA app.
- The Aadhaar number for face verification is sealed in the page with the ABHA service's public key
  (`GET claims/abha/certificate`, from the M1 encryption service), so the server never sees it in clear.
- Tokens are kept in `NhcxBiometricAuth` and never leave the server. A held `Preauth` token rides on the eligibility checks
  (once a patient is linked), the pre-authorisation, its enhancements and query answers, for any insurer, and the consent form is
  then left out. A lapsed user token is refreshed before the send; if that fails the send goes out as before.
- The user-token header is `Nhcx:BiometricTokenHeader`, default `x-hcx-user-token`, because NHA has not published the name. Correct
  it from the onboarding letter. The production hosts (`Nhcx:Urls:Biometric`, `Face`, `FaceQr`) also come from that letter.
- The Discharge stage card and the handover of the case's attempts to the patient on admission linking are ready in the API
  (`NhcxBiometrics.OnAdmissionLinkedAsync`) and get wired into the Claim tab in phase 7.

## Phase 6 choices (part 2)

- Withdrawing a pre-authorisation and asking where it stands sit on one card under the pre-authorisation, shown once it has been sent.
  No database change was needed: the cancel columns on `NhcxClaimPreauth` and the `NhcxClaimEnquiry` table came with phase 2.
- An accepted withdrawal, whether it comes back as a Task (C7) or as a ClaimResponse adjudicated cancelled (C5), gives the case a
  fresh claim number. The withdrawn number stays on the leg and the insurer's reference moves to `CancelledPreauthRef`.
- The automatic withdrawal runs every 15 minutes in `NhcxPreauthWithdrawBackgroundService`. It sends reason `other` with the note
  "Patient not admitted within 72 hours of the approval." and tries each case once; a refusal or failed send is left for the desk.
  The card warns the desk of the deadline while no admission is linked. `Nhcx:PreauthAutoCancelHours` = 0 turns it off.
- "Ask where it stands" is offered only while the pre-authorisation waits for a payer that answers a status Task (the private
  default). PMJAY answers none, so its claim search (`v1/search/submit`) comes with the claim in phase 7, where it belongs.

## Phase 6 choices (part 1)

- Diagnoses are picked from the 1HMS ICD-10 list (`LookupMaster`, type `ICD10`). 1HMS holds no ICD-10 to SNOMED CT map, so each
  diagnosis goes out as ICD-10 alone, which F8 allows; a map can be added later without changing the screens.
- The care team names 1HMS doctors (`Doctors.DoctorID`); a doctor's HPR ID is sent when set, else the doctor's 1HMS id, and the
  degree is read off the written qualification as F16 says.
- Files are stored with the case in `NhcxClaimDocument.Data` (at most 10 MB each), not in MinIO, so what the insurer was sent can
  never change underneath the case.
- "From records" (attaching an ABDM health record as FHIR instead of a scan) is left for later: 1HMS's M2 record builders exist, but
  wiring them in is a piece of its own. The desk uploads files meanwhile.
- D27 (custom line items) is retired by the spec and not created.

## Phase 5 choices

- The package master is held per case (D10), with the newest ready copy of the same policy, facility and payer reused instead of
  asking again (`plan.scope`). A copy keeps no ResponseJson; the source row holds the audit copy.
- The plan is fetched by itself once a validation opens a case in force, and when the desk chooses the patient on a family card
  (`plan.trigger`, `Nhcx:PlanTrigger` = automatic). From the callback it runs beside the answer in its own scope
  (`INhcxFollowUps`), never inside it, and never raises.
- Every field the payer sends is stored (`plan.fields`): the plan's period, aliases, owner and exclusions go to a new
  `NhcxClaimPlan.DetailsJson`, shown under the plan's "More" section on the tab.
- The D11 and D16 uniqueness rules include the package name, too long for an index key in SQL Server, so the API enforces them
  before writing and the indexes serve the reads.
- The case page re-reads itself every 60 seconds while the validation or the plan is with the payer (`responses.check`,
  `Nhcx:ResponsePollSeconds`); the two check cards use the payer's `check_poll_seconds` and stop after 10 minutes. Ledger polling
  (A10 to A13) is still to come, so for now an answer arrives through the callback.
- `Nhcx:PreauthAutoCancelHours` (72) is in place for phase 6, which withdraws an approved pre-authorisation with no admission.
- The screens say "insurer" and plain words throughout ("package list", "Ward / ICU", "Approval and documents needed",
  "What the policy covers"); the server's refusals keep the spec's wording.

## Phases

| # | Phase | Status | Exit condition | Evidence |
|---|---|---|---|---|
| 1 | Foundation: the in-process gateway (G1 to G10), settings, inbound door wired to a stub C1 that answers `unmatched` | done | gateway sends and receives in dry-run tests; inbound door answers 202 | 35 NHCX unit tests pass; `create_nhcx_ledger_2026_12.sql` |
| 2 | Data: claim and leg tables (D9, D10, D13, D18 to D21, D23, D24, D29, D30), D1 to D3 field changes, the real C1 dispatch and the message archive | done | C1 routes a delivered reply to its leg by correlation id | 17 more NHCX unit tests (52 in all) pass; `create_nhcx_claims_2026_12.sql`; C2 to C10 answer `unmatched` until their phase builds them |
| 3 | Claims settings and participant master: S19 and S20 under Claims, D32 and its daily refresh, D33 payer configuration, key slots and rotation, registry fetch and update, G11 startup checks | done | settings page shows the registry record and certificate verdicts | 19 more API tests (71 NHCX in all) and 3 screen tests pass; `create_nhcx_settings_2026_12.sql`; screens at `/claims/settings` and `/claims/settings/payers` |
| 4 | Policy and eligibility: A1, A2, C2, F2, F3, F15 to F18, S1, S2, S3, S5, S6 shell, S17 | done in code; sandbox T3 run waits for NHCX on Dev | T3 policy search and eligibility passes against the sandbox | 23 more API tests (94 NHCX in all) and 4 screen tests pass; screens at `/claims`, `/claims/new`, `/claims/:id/validating`, `/claims/:id`, `/claims/discover` |
| 5 | Insurance plan and line items: A3, C3, C4, F4 to F6, D10 to D16, S7, S8 | done in code; sandbox T4 run waits for NHCX on Dev | T4 plan and authorisation requirements pass | 27 more API tests (121 NHCX in all), read against NHA's own example replies, and 3 screen tests pass; `create_nhcx_plan_lines_2026_12.sql`; the Pre-authorisation tab of `/claims/:id` |
| 6 | Pre-authorisation: A4, A6, C5, C7, C8, F7 to F10, F19, D17 to D19, D25 to D29, S4, S9, S18 | done in code: A4, A6 cancel and status, A18, C5, C7, C8, F7 to F10, F19, D17, D18, D25, D26, D28, D29, D31, S4, S9, S18 | T5 to T9 pass | part 1: 15 more API tests (136 NHCX in all) and 2 screen tests pass; `create_nhcx_preauth_2026_12.sql`. Part 2: 8 more API tests (144 NHCX) and 2 screen tests; no migration. Part 3: 6 more API tests (150 NHCX) and 2 screen tests; `create_nhcx_biometric_auth_2026_12.sql` |
| 7 | Payer communication: A7, C9, F11, F12, D23, S10 | done in code: A7 reply and acknowledgement, C9, F11, F12 (generic and PMJAY shapes), S10 as the Messages tab; 13 more API tests (163 NHCX) and 3 screen tests; no migration (D23 came with phase 2) | T7 query answered passes | |
| 8 | Claim: A5, C6, D20, S11 | done in code: A5 (discharge, claim and both query answers), C6 with the discharge verdicts 261/262/263, D20, S11 as the Claim tab with the admission link, discharge, claim documents and forms, the Discharge stage proof of presence; 4 more API tests (167 NHCX) and 3 screen tests; no migration (D20 came with phase 2) | T10 and T12 pass | |
| 9 | Payment: A8, C10, F13, F14, D21, D22, S12 | done in code: C10 (record, update the same payment, post to the bill, acknowledge), A8, F13, F14, D22 (new table), S12 as the Payments tab; 10 more API tests (177 NHCX) and 2 screen tests; `create_nhcx_payment_detail_2026_12.sql` | T11 passes | |
| 10 | Patient and practitioner field changes: HPR id and qualification on doctors (D2), ABHA lookups (S13 to S16) | pending | doctors carry an HPR id for the care team | |
| 11 | Navigation: the Claims entry in the side rail, Claims settings inside it | pending | the desk reaches every claims screen from the rail | |

Then the end-to-end tests (L8): T3 to T12 for private insurers, T13 to T19 for PMJAY, each through the screens and
from the command line, against the NHCX sandbox.

## Before the sandbox tests

- NHCX participant for GLISAN Hospital in the sandbox: `participant/create` with the ABDM sandbox client id, giving
  the participant code, the encryption certificate and the endpoint URL `https://1hms-dev-api.nexeagle.com/nhcx/in`.
- The private key that matches that certificate, set on the Dev VM as `Nhcx__Participant__PrivateKey` (or a key file
  outside the repository), never committed.
- `Nhcx__Enabled=true` and `Nhcx__Participant__ParticipantId` on the Dev VM.
- Caddy and nginx body limits on the API host raised to 100 MB for `/nhcx/in/*` (a PMJAY package master is about 45 MB).
- Production: the callback must be HTTPS (TLS 1.2+) on a domain hosted in India, with NHCX's three addresses
  (3.109.99.210, 13.126.152.0, 13.200.129.223) allowed in.
