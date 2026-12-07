# Report Card System — Frontend Build Prompt

You are building the **term report card** feature in the BlueTHub frontend (React/Vite, Turborepo + pnpm, `apps/web`). The backend is finished and lives under `/api/report-card/...`. This document is everything you need. Build against it exactly; do not invent endpoints or fields. If something below is unclear, ask before guessing.

---

## 0. Ground rules

- **Headers on every call:** `Authorization: Bearer <token>`, `X-Tenant-ID: <subdomain>`.
- **Response envelope** (every endpoint):
  ```json
  { "responseMessage": "...", "responseCode": "99000", "status": "successful", "data": { } }
  ```
  `99000` = success (HTTP 200). `99001` = 400 validation (show `responseMessage` to the user), `99134` = 404, `AX1003` = 403, `99161` = 409 conflict (state changed, tell the user to reload), `99101` = 500.
- **Roles** (from the JWT `role` claim): `Student`, `HeadTeacher`, `Administrator`, `SuperAdministrator`, `SubjectTeacher`, `ClassTeacher`, `Parent`.
- **Dates** are UTC ISO strings. Show them in the school's local time (Africa/Lagos, WAT).
- **Scores are 0–100 numbers.** Marks (`caMarks`, `examMarks`, `total`) are out of the school's split (default CA 40 + Exam 60 = 100).
- **The backend never produces the PDF.** You build the printable card in the browser from the JSON (section 6).
- **Never send scores or student names** to the client-error endpoint (section 7).
- All screens must work on a **low-end Android phone** and on desktop.

---

## 1. Who uses what (build one area per role)

| Area | Roles | Screens |
|---|---|---|
| A. School settings | Administrator with ManageReportCards permission, SuperAdministrator | Settings, template picker |
| B. Subject scores | ClassTeacher (their own class), HeadTeacher, Administrators | Items setup, preview/generate, manual scores |
| C. Class cards | ClassTeacher (their class), HeadTeacher, Administrators | Build, card list, card editor, submit |
| D. Approval | HeadTeacher, Administrator with ManageReportCards, SuperAdministrator | Review queue, approve/reject, publish |
| E. Print | Same as C/D plus Student and Parent for published cards | Single card print, class bulk print |
| F. Student/Parent view | Student, Parent | List of own/child's cards, open one, print |

**Only the Administrator, SuperAdministrator, HeadTeacher and ClassTeacher generate or touch report cards. SubjectTeacher, Student and Parent never see the report-card builder** (students and parents only see published cards, Area F). A ClassTeacher works only on their own class; HeadTeacher and admins on every class. Hide menu entries a role cannot use. Server enforces everything, but never show a button that will certainly return 403.

---

## 2. Area A — School settings

### `GET /api/report-card/settings` (staff)
```json
{
  "isCustomised": false,
  "caMaxMarks": 40, "examMaxMarks": 60, "ratingMax": 5, "annualSummary": false,
  "templateKey": null, "templateOptions": null,
  "gradeBands": [
    { "grade": "A", "minScore": 70, "maxScore": 100,  "meaning": "Excellent" },
    { "grade": "B", "minScore": 60, "maxScore": 69.99, "meaning": "..." }
  ],
  "behaviourItems": ["Punctuality", "Neatness", "..."]
}
```
`isCustomised=false` means these are defaults the school has not saved yet; show a hint "Using default settings".

### `PUT /api/report-card/settings` (Administrator with ManageReportCards, or SuperAdministrator)
```json
{
  "caMaxMarks": 40, "examMaxMarks": 60,
  "ratingMax": 5, "annualSummary": false,
  "templateKey": "classic", "templateOptions": "{\"bw\":true}",
  "gradeBands": [ { "grade": "A", "minScore": 70, "meaning": "Excellent" }, ... ],
  "behaviourItems": ["Punctuality", "Neatness"]
}
```
Rules to enforce in the form (server re-checks):
- `caMaxMarks + examMaxMarks` must equal **100**. Use two linked inputs: editing one sets the other.
- `ratingMax` 3–10.
- Grade bands: the admin enters **only the lowest score per grade**. Never ask for a top score; the server derives it. Show the derived range read-only. Bands must start at 0 (lowest grade min = 0).
- Behaviour items: max 30, add/remove/reorder. Sending `null` keeps the current list.
- `templateKey` max 50 chars; `templateOptions` is a **JSON string** (max 4000 chars) that you define (colours, black-and-white, signature image URLs, etc.).
- A 403 here means the admin lacks permission 512 — show "Ask a super administrator to give you the Manage Report Cards permission."

### Template picker
Offer at least 3 templates. Save the choice in `templateKey`. Every template **must look correct in black and white** (many schools print on mono printers). Provide a "Black and white" toggle stored in `templateOptions`. A preview uses fake sample data, never real students.

---

## 3. Area B — Subject scores (per class + subject + term)

You always need three ids: `classroomId`, `subjectId`, `termId`. Get terms from `GET /api/Calendar/sessions/current` (or `/sessions`). If the school has no calendar, show "Set up the academic calendar first."

A subject's score is built from **items**. An item is a Quiz (by code), an Assessment (by id) or a Manual entry. One item may be the **exam**; the rest make up the CA.

### 3.1 Pick items
`GET /api/report-card/subjects/candidates?classroomId&subjectId&termId`
```json
{ "quizzes":     [ { "sourceId": "QUIZ-1", "name": "Algebra Intro", "inTerm": true } ],
  "assessments": [ { "sourceId": "guid",   "name": "Mid-term test", "inTerm": true } ] }
```
Items with `inTerm=true` come first; label the others "outside this term".

### 3.2 Saved items
`GET /api/report-card/subjects/items?classroomId&subjectId&termId`
```json
{ "missedRule": "Skip",
  "items": [ { "id": "guid", "itemType": "Assessment", "sourceId": "guid", "name": "Test 1",
               "fixedWeight": null, "isExam": false, "attemptRule": "First",
               "displayOrder": 1, "effectiveWeight": 25 } ] }
```
`effectiveWeight` is the % of the CA each item is worth after sharing. Show it live next to each item.

### 3.3 Save items — `PUT /api/report-card/subjects/items`
```json
{ "classroomId": "guid", "subjectId": "guid", "termId": "guid",
  "missedRule": "Skip",
  "items": [
    { "id": null, "itemType": "Assessment", "sourceId": "guid", "name": "Test 1",
      "fixedWeight": 50, "isExam": false, "attemptRule": "Latest" },
    { "itemType": "Manual", "sourceId": null, "name": "Practical", "fixedWeight": null, "isExam": false },
    { "itemType": "Assessment", "sourceId": "guid", "name": "Exam", "isExam": true, "attemptRule": "First" }
  ] }
```
Form behaviour:
- `itemType`: `Quiz` | `Assessment` | `Manual`. `sourceId` required for Quiz/Assessment, null for Manual.
- **Weight per item:** a toggle "Fixed %" vs "Share the rest equally". Fixed → `fixedWeight` (0.01–100); shared → `null`. Ignored for the exam item.
- Fixed weights may **not exceed 100%**. If no item shares the rest, fixed weights must **total exactly 100%**. Validate in the UI and show the running total.
- **Attempt rule** (Quiz/Assessment): `First` (the official first attempt) | `Highest` | `Latest`. Default `First`. Hide for Manual.
- **Exam:** at most one item with `isExam: true`.
- Max 20 items.
- **Missed rule (one per subject):** `Skip` (default) or `Zero`. Explain in plain words with the example: items 1–4, student missed item 3. *Skip* = average over what they took; *Zero* = the missed item counts as 0. Fixed-weight items keep their weight under Skip; shared items re-divide what is left.
- Send the **whole list** every time; it replaces the previous one. Send `id` for existing items so they keep their saved entries.

### 3.4 Preview and generate
- `GET /api/report-card/subjects/preview?...` — computes, **saves nothing**.
- `POST /api/report-card/subjects/generate?classroomId&subjectId&termId` — computes and saves. Returns the same shape. Refused (409) once any card for that class/term is PendingApproval/Approved/Published; show the message.
- `GET /api/report-card/subjects/sheet?...` — last saved results.

Shape of all three:
```json
{ "saved": true, "missedRule": "Skip", "caMaxMarks": 40, "examMaxMarks": 60,
  "items": [ { "id": "guid", "itemType": "Assessment", "name": "Test 1", "isExam": false,
               "attemptRule": "First", "fixedWeight": null, "effectiveWeight": 25 } ],
  "students": [ {
      "studentId": "guid", "name": "Ada Obi",
      "entries": [ { "itemId": "guid", "score": 80, "autoScore": 80, "source": "Auto",
                     "taken": true, "pendingGrading": false } ],
      "caPercent": 78.5, "examPercent": 64, "caMarks": 31.4, "examMarks": 38.4,
      "total": 69.8, "grade": "B", "examMissed": false, "missedItems": 1, "hasPendingGrading": false } ] }
```
Table UI: one row per student, one column per item, then CA, Exam, Total, Grade.
- `taken=false` → show "—" (not 0) and a "Missed" tag.
- `source`: `Auto` (system), `Manual` (typed), `Override` (typed over an auto score) — show a small marker on Override.
- `pendingGrading=true` → warning icon "waiting for manual grading". A card cannot be submitted while any subject has pending grading.
- `examMissed=true` → "Exam missed".

### 3.5 Type a score — `PUT /api/report-card/subjects/score`
```json
{ "itemId": "guid", "studentId": "guid", "scorePercent": 72 }
```
`scorePercent: null` clears it. After a manual score, **call generate again** to refresh totals (the response says so). Editable cells: Manual items, and any Auto item (becomes an Override that survives regenerate). Disable all editing once cards are submitted/approved.

Permissions: a ClassTeacher works only on their own class; head teacher/admins on all classes. A SubjectTeacher gets 403 on every one of these endpoints — do not show the screens to them. A 403 means "not your class".

---

## 4. Area C — Class cards

### 4.1 Build — `POST /api/report-card/build`
```json
{ "classroomId": "guid", "termId": "guid" }
```
This **queues a background job** (many schools build at term end). Response is a job:
```json
{ "jobId": "guid", "classroomId": "guid", "termId": "guid", "status": "Queued",
  "total": 32, "done": 0, "error": null, "createdAt": "...", "finishedAt": null }
```
Poll `GET /api/report-card/jobs/{jobId}` every 2 seconds (back off to 5 s after 30 s) until `status` is `Done` or `Failed`. Show a progress bar `done / total`. On `Failed`, show `error` and a Retry button. If a build is already running for that class/term the same job comes back — just keep polling it. Stop polling when the user leaves the screen.

Before building, every subject should have generated results (section 3). Warn the teacher if some subjects have none.

### 4.2 Class list — `GET /api/report-card/cards?classroomId&termId`
```json
[ { "studentId": "guid", "name": "Ada Obi", "cardId": "guid|null", "status": "Draft",
    "averageScore": 69.8, "classPosition": 3, "classSize": 32, "showPosition": false,
    "subjectsGenerated": 9, "subjectsPendingGrading": 0, "hasRemark": true } ]
```
`status`: `NotBuilt` (no card yet), `Draft`, `PendingApproval`, `Approved`, `Published`. Show a coloured badge and a filter by status. `cardId` is null for `NotBuilt`.

### 4.3 Position toggle — `PUT /api/report-card/classes/{classroomId}/terms/{termId}/show-position`
```json
{ "show": true }
```
A switch "Show class position on the cards". Applies to all unapproved cards of the class. Default off. Position is the **class teacher's choice** — word it that way.

### 4.4 Card editor — `GET /api/report-card/cards/{cardId}`
```json
{ "cardId": "guid", "status": "Draft", "reviewNote": null,
  "school": { "name": "...", "logoUrl": "...", "address": "..." },
  "templateKey": "classic", "templateOptions": "{...}",
  "studentId": "guid", "studentName": "Ada Obi",
  "classroomId": "guid", "className": "SS1 A", "termId": "guid", "termName": "First Term", "sessionName": "2026/2027",
  "averageScore": 69.8, "classPosition": 3, "classSize": 32, "showPosition": false,
  "attendance": { "present": 54, "total": 60 },
  "classTeacherRemark": null, "headTeacherRemark": null, "ratingMax": 5,
  "gradeBands": [ ... ],
  "subjects": [ { "subject": "Mathematics", "caMarks": 31.4, "examMarks": 38.4, "total": 69.8,
                  "grade": "B", "examMissed": false, "hasPendingGrading": false } ],
  "behaviour": [ { "item": "Punctuality", "rating": null, "comment": null } ] }
```
- If `reviewNote` is not null, show it in a prominent banner: the approver sent the card back and this is why.
- Attendance `0 / 0` means no register sessions exist; show "Not recorded" instead of "0 of 0".

### 4.5 Save — `PUT /api/report-card/cards/{cardId}` (Draft only)
```json
{ "classTeacherRemark": "A hardworking pupil...",
  "behaviour": [ { "itemName": "Punctuality", "rating": 4, "comment": "Always early" } ] }
```
- Remark max **1000** chars (show a counter). Comment max **300**.
- Rating `1..ratingMax`, shown as stars or a segmented control. Optional per item.
- `itemName` must exactly match an item from the card's `behaviour` list.
- Send only the rows that changed. Autosave on blur with a "Saved" indicator is recommended.
- 409 means the card is no longer a draft → lock the form and reload.
- When the card is not `Draft`, render the whole editor **read-only**.

Quick-entry: for a whole class, offer a "next student" button so a teacher can run through 30 cards fast.

### 4.6 Submit — `POST /api/report-card/cards/{cardId}/submit`
Draft → PendingApproval. Disable the button until a remark exists. The server refuses with a readable message if the remark is missing, there are no generated subject results, or a subject is still waiting for manual grading — show `responseMessage` as-is. After submit the card is locked.
Provide a "Submit all ready cards" action for the class (loop; show a result summary of successes and failures).

---

## 5. Area D — Approval and publishing

Approvers: HeadTeacher, Administrator with ManageReportCards, SuperAdministrator.

- Review queue: use the class list (4.2) filtered to `PendingApproval`.
- Open a card with `GET /api/report-card/cards/{cardId}` (read-only view).
- **Approve** — `POST /api/report-card/cards/{cardId}/approve` with `{ "headTeacherRemark": "optional, max 1000" }`. Freezes the card. **No score field exists and none may be shown as editable** — approvers can never change scores.
- **Reject** — `POST /api/report-card/cards/{cardId}/reject` with `{ "reason": "required, max 500" }`. Card returns to Draft and the class teacher sees the reason (`reviewNote`).
- **Publish** — `POST /api/report-card/classes/{classroomId}/terms/{termId}/publish`. Makes every **Approved** card of that class and term visible to students and parents. Confirm first: "Students and parents will see these cards. Publish N cards?" Cards not yet approved are untouched.
- A "Approve all pending" bulk action is welcome (loop and summarise).

Status flow to show as a stepper: `Draft → PendingApproval → Approved → Published`.

---

## 6. Area E — Printing / PDF (all done in the browser)

The backend only returns data. Build the PDF/print layout on the client. **Server resources must not be used for rendering.**

### Data sources
- **One card:** `GET /api/report-card/cards/{cardId}/print` (Student own-published, Parent child's-published, class-level staff for Approved/Published).
  ```json
  { "cardId": "guid", "status": "Published", "showPosition": false,
    "approvedAt": "...", "publishedAt": "...",
    "card": { /* the frozen snapshot: same fields as 4.4, exactly as approved */ } }
  ```
  `card.classPosition` / `card.classSize` are already `null` when position is hidden. **Never print a position that is null.** Always print from this frozen data, never from the editable card endpoint.
- **Whole class:** `GET /api/report-card/class-print?classroomId&termId&page=1&pageSize=10`
  ```json
  { "page": 1, "pageSize": 10, "total": 32, "totalPages": 4, "cards": [ { /* same shape as above */ } ] }
  ```
  Max `pageSize` is 20. Fetch page by page; **never load a whole class into memory at once** — render, print/save, release, next page. Show "Page 2 of 4".

### Layout requirements
- A4 portrait, one student per page (page-break between students).
- Content: school logo + name + address, student name, class, term + session, subjects table (CA, Exam, Total, Grade), average, grade key (`gradeBands`), attendance (present of total), behaviour ratings with comments, class teacher remark, head teacher remark, position only if present, signature lines, and (when added) QR + verification code.
- **Black-and-white safe:** never rely on colour alone. Use borders, bold, and shading that survives mono printing. Grade and rating must be readable as text/stars-as-numbers, not only colour.
- Fonts embedded or system-safe; long names and long remarks must wrap, never overflow.
- Handle missing data gracefully: `logoUrl` empty → skip the logo; `headTeacherRemark` null → leave the line blank; `examMissed` → show "Absent" in the exam column.
- Use print CSS (`@media print`, `@page { size: A4; margin: 12mm }`) or a client-side PDF library. Test on a low-end phone: if memory is tight, fall back to "Print" via the browser rather than building a PDF in memory.
- Rendering at 60+ cards: process one page of 10 at a time and free memory between pages.

### Template key
Use `card.templateKey` to choose the layout and `card.templateOptions` (parse the JSON in a try/catch; fall back to defaults) for colours/options. Unknown key → fall back to the classic template, never crash.

---

## 7. Error logging (required)

Every failure while loading, drawing, saving or printing a card must be reported:

`POST /api/report-card/client-error` (any signed-in role)
```json
{ "cardId": "guid-or-null", "templateKey": "classic",
  "step": "loading-data | drawing | saving-file | printing",
  "message": "short description of what failed (max 1000)",
  "device": "Chrome 120 / Android 12 / low memory (max 300)" }
```
- **Never include scores, names, remarks or any student data** in `message` or `device`.
- Capped at 20 per user per hour; ignore failures of this call itself (never show them to the user).
- Wrap the print/PDF pipeline in try/catch, show the user a friendly "Could not create the report card. Try again or use a different device", then log.

---

## 8. Area F — Student and Parent

- **Student:** `GET /api/report-card/mine` → list of own **published** cards, newest term first.
- **Parent:** `GET /api/User/my-children` to list children, then `GET /api/report-card/children/{studentId}/cards` for that child's published cards.

Both return:
```json
[ { "cardId": "guid", "termId": "guid", "termName": "First Term", "sessionName": "2026/2027",
    "className": "SS1 A", "averageScore": 69.8, "publishedAt": "..." } ]
```
Tap a card → `GET /api/report-card/cards/{cardId}/print` → view and print (section 6). An empty list shows "No report cards have been published yet." A 404 on a card means it is not theirs or not published — show "Report card not available".

---

## 9. Navigation suggestion

- Class teachers: **Reports → Subject scores** (B), **Reports → My class cards** (C). Subject teachers get no Reports menu.
- Head teacher/admins: **Reports → Approvals** (D), **Reports → Settings** (A, only if allowed).
- Student/Parent: **Report cards** (F).

---

## 10. States every screen needs

Loading skeleton, empty state, error state with Retry, optimistic "Saving…/Saved" indicators, disabled controls while a request is in flight (prevent double submit), and a clear read-only mode once a card is not a draft.

## 11. Coming later (do not build yet, but leave room)

- **Verification code + QR** on the printed card, with a public check page. Reserve a spot in the layout (bottom right of the page). The backend will add `verificationCode` to the frozen card.
- AI-drafted remark suggestions (a "Suggest remark" button on the card editor).
- Annual summary for third term (`annualSummary` setting already exists; only show a toggle in settings for now).
- Publish notifications.

## 12. Acceptance checklist

- [ ] Admin saves settings; CA+Exam must total 100; bands entered by lowest score only.
- [ ] Teacher picks quizzes/assessments/manual items, sets fixed or shared weights, attempt rule, exam item, missed rule; live effective weights shown.
- [ ] Preview → Generate → manual override → Generate again keeps the override.
- [ ] Build shows progress for the job and handles Failed + Retry.
- [ ] Card editor: ratings, comments, remark (counter), read-only when not Draft, review note banner after rejection.
- [ ] Submit blocked/explained when remark missing or grading pending.
- [ ] Approve (optional remark, no score editing anywhere), Reject (reason), Publish (confirm).
- [ ] Print uses frozen data only, hides null position, black-and-white safe, paged bulk print.
- [ ] Student and parent see only published cards.
- [ ] Failures are logged through `client-error` with no personal data.
