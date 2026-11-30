# Findings, M1 ui run

Written 2026-11-20 from M1_ABHA_CREATION_VERIFICATION_SCAN_AND_SHARE.xlsx for a private entity. Each FAIL and CONDITIONAL PASS, its functionality, and the screen requirement that states the check for it: in its own functionality file, or in the one a row there hands it to.

| Case | Result | Functionality | Screen requirement stating its check |
|---|---|---|---|
| CRT_ABHA_104 | CONDITIONAL PASS | Create ABHA by Aadhaar OTP (`create-abha-aadhaar-otp`) | yes: "The Aadhaar field takes 12 digits and nothing else. Fewer or more digits, a letter or a special character shows..." |
| CRT_ABHA_105 | FAIL | Create ABHA by Aadhaar OTP (`create-abha-aadhaar-otp`) | yes: "The OTP screen names where the OTP went with the masked mobile the `request/otp` response carries in `message`, as..." and 2 more |
| CRT_ABHA_109 | FAIL | Create ABHA by Aadhaar OTP (`create-abha-aadhaar-otp`) | yes: "Resend stays disabled for 60 seconds after each send, and enables itself after that" and 2 more |
| CRT_ABHA_112 | FAIL | Create ABHA by Aadhaar OTP (`create-abha-aadhaar-otp`) | yes: "`isNew` `false` is not a stop and not an error screen. Carry on from that response exactly as for a new account" and 5 more |
| CRT_ABHA_113 | CONDITIONAL PASS | Create ABHA by Aadhaar OTP (`create-abha-aadhaar-otp`) | yes: "`isNew` `false` is not a stop and not an error screen. Carry on from that response exactly as for a new account" and 2 more |
| CRT_ABHA_116 | FAIL | Create ABHA by Aadhaar OTP (`create-abha-aadhaar-otp`) | yes: "Before registering, search your own records by mobile, name, gender and age, and by your own beneficiary id when one..." |
| VRFY_ABHA_101 | FAIL | Log in with ABHA number (`login-abha-number`) | yes: "Build both routes: ABHA number with Aadhaar OTP, and ABHA number with the ABHA linked mobile OTP. The deployment..." and 5 more |
| VRFY_ABHA_201 | FAIL | Log in with ABHA number (`login-abha-number`) | yes: "Build both routes: ABHA number with Aadhaar OTP, and ABHA number with the ABHA linked mobile OTP. The deployment..." and 5 more |
| VRFY_ABHA_102 | FAIL | Log in with ABHA address (`login-abha-address`) | yes: "Search the address first. Offer exactly the methods the search response lists in `authMethods`, and nothing your..." and 2 more |
| VRFY_ABHA_202 | FAIL | Log in with ABHA address (`login-abha-address`) | yes: "Search the address first. Offer exactly the methods the search response lists in `authMethods`, and nothing your..." and 1 more |
| VRFY_ABHA_302 | FAIL | Find a forgotten ABHA by mobile (`find-abha-mobile`) | yes: "Search first and list every ABHA on the mobile, each with enough to tell them apart: the masked ABHA number, the..." and 1 more |
| VRFY_ABHA_303 | FAIL | Find a forgotten ABHA by mobile (`find-abha-mobile`) | yes: "A mobile with no ABHA shows "ABHA details not found. We did not find any ABHA number linked to this mobile number...." |
| VRFY_ABHA_304 | FAIL | Find a forgotten ABHA by mobile (`find-abha-mobile`) | yes: "No OTP is sent before a profile is chosen. Send OTP appears only after the choice, and the OTP request carries the..." and 1 more |
| VRFY_ABHA_305 | FAIL | Find a forgotten ABHA by mobile (`find-abha-mobile`) | yes: "After the OTP verifies, open the chosen profile only, never another ABHA on the same mobile" |
| VRFY_ABHA_306 | FAIL | Find a forgotten ABHA by mobile (`find-abha-mobile`) | none, it hands the case to login-abha-number, which states no check for its case of the same title: Catalogue issue to file, below |
| VRFY_ABHA_308 | FAIL | Find a forgotten ABHA by mobile (`find-abha-mobile`) | yes: "When the chosen ABHA is already linked in your records, show "This ABHA profile is already linked to HMIS..." |
| VRFY_ABHA_401 | CONDITIONAL PASS | Log in with Aadhaar OTP (`login-aadhaar-otp`) | none, it hands the case to create-abha-aadhaar-otp, which states no check for its case of the same title: Catalogue issue to file, below |
| VRFY_ABHA_403 | FAIL | Log in with Aadhaar OTP (`login-aadhaar-otp`) | yes: "The OTP screen says where the OTP went, as the case's steps write it: "OTP sent to Aadhaar linked mobile number..." and 1 more |
| VRFY_ABHA_404 | FAIL | Log in with Aadhaar OTP (`login-aadhaar-otp`) | yes: "The OTP screen says where the OTP went, as the case's steps write it: "OTP sent to Aadhaar linked mobile number..." and 1 more |
| VRFY_ABHA_405 | CONDITIONAL PASS | Log in with Aadhaar OTP (`login-aadhaar-otp`) | yes, through create-abha-aadhaar-otp, its rule for CRT_ABHA_106: "Resend stays disabled for 60 seconds after each send, and enables itself after that" |
| TAGGING_UNIQUEPATIENTID_UNIQUEABHANUMBER | FAIL | Link one ABHA number to one patient record (`link-one-abha-per-patient`) | yes: "Before creating a patient id, look up the ABHA number in your records" and 2 more |

## Catalogue issues to file

Not filed. Paste each into a new issue on the ABDM Developer Portal repository. Write the observed line in your own words, with no Aadhaar number, mobile, ABHA number, ABHA address or name.

### VRFY_ABHA_306: no screen requirement in find-abha-mobile

```text
Title: find-abha-mobile: no screen requirement states the check for VRFY_ABHA_306
Functionality: Find a forgotten ABHA by mobile (find-abha-mobile), references/functionalities/find-abha-mobile.md
Case: VRFY_ABHA_306, FAIL in a ui run for a private entity
Why: it hands the case to login-abha-number, which states no check for its case of the same title
Expected Result: 1. ABHA profile details should be auto-populated in the HMIS registration form. 2. Name, date of birth / age and gender should be non-editable. 3. Editable fields such as address, email, mobile number, state, district and city should be editable as per business rules. 4. Retrieved ABHA number and ABHA address should be linked with the HMIS Beneficiary ID after successful registration/linking.
Observed: <one line, in your own words>
Asked: a screen requirement in the functionality file that states the check for VRFY_ABHA_306, so the next integrator builds for it before the test.
```

### VRFY_ABHA_401: no screen requirement in login-aadhaar-otp

```text
Title: login-aadhaar-otp: no screen requirement states the check for VRFY_ABHA_401
Functionality: Log in with Aadhaar OTP (login-aadhaar-otp), references/functionalities/login-aadhaar-otp.md
Case: VRFY_ABHA_401, CONDITIONAL PASS in a ui run for a private entity
Why: it hands the case to create-abha-aadhaar-otp, which states no check for its case of the same title
Expected Result: Display a relevant error message.
Observed: <one line, in your own words>
Asked: a screen requirement in the functionality file that states the check for VRFY_ABHA_401, so the next integrator builds for it before the test.
```
