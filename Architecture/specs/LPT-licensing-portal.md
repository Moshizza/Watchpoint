# LPT — Licensing Portal (company side)

| | |
|---|---|
| Spec id | LPT |
| Projects | `src/portal/Watchpoint.Portal` (ASP.NET Core API + hosted UI), `src/portal/Watchpoint.Portal.Signer` (isolated signing service), `src/portal/ui` (React app), shares `src/service/Watchpoint.Licensing.Format` |
| Milestone | M7 |
| Tasks | T7.03 (§4–§8), T7.04 (§9) |
| Event id range | 6000–6099 (portal is a separate product; its own range) |
| Design docs | [Licensing §6–§7](../../docs/modules/licensing.md#6-activation-flow) |

## 1. Purpose and scope

A separate web application **operated by the company** (not shipped to customers) where:

- partners and customers have accounts and see their sites, licences and requests;
- orders (from sales/ERP) generate **activation codes**;
- sites submit activation/modification/re-host/renewal requests (online API or uploaded
  `.wprq` files);
- the **licensing team reviews every request** (never automatic issuance) with anomaly
  detection, and issues signed licences through an isolated **signer**;
- online sites download issued licences automatically and check in (online-validated);
- renewals reminders and reporting.

## 2. Dependencies and technology

ASP.NET Core 10 minimal APIs, EF Core + PostgreSQL 17 (own database, separate from any customer
site), ASP.NET Core Identity (accounts, TOTP and WebAuthn MFA mandatory for staff and partners),
staff sign-in through the company OIDC provider (configurable), MailKit (e-mails), React 19 +
shadcn/ui + i18next (en/fr/ar), `Watchpoint.Licensing.Format` (documents, canonical JSON,
verification), NSec (Ed25519), Pkcs11Interop (Apache-2.0) for signing with an HSM, gRPC between portal and signer, Serilog,
OpenTelemetry. Deployed as containers (portal API, signer, PostgreSQL) on company
infrastructure.

## 3. Layout

The portal has its own solution `src/portal/Portal.slnx`, its own tests in `tests/portal/`, its own database and its own job in CI. It
shares one project with the product, `Watchpoint.Licensing.Format`, and nothing of it is in an image or installer of the product
(LPT-U-084, LPT-U-085). Its pages are a package of the pnpm workspace and use `@watchpoint/ui`, `@watchpoint/i18n` and the lint rules of the
product's interface, so a change of those starts the portal's job too.

Log event ids: 6000–6099 ([README §8](../README.md#8-observability-conventions)).

```
src/portal/
├── Watchpoint.Portal/
│   ├── Accounts/ (organisations, users, roles, partner→customer relations)
│   ├── SignIn/ (password, second factor, staff provider, sessions)
│   ├── Orders/ (orders, items, activation codes, ERP import)
│   ├── Sites/ (sites, installations, node public keys, licence history)
│   ├── Requests/ (intake API, file upload, verification, anomaly detection, review workflow)
│   ├── Issuance/ (licence builder from order + request, signer client)
│   ├── CheckIn/ (online-validated sites, duplicate detection)
│   ├── Renewals/ (reminders, renewal orders)
│   ├── Reporting/
│   ├── Notifications/ (e-mail templates en/fr/ar)
│   ├── Audit/ (append-only portal audit)
│   ├── Storage/ (database, migrations, `migrate`)
│   └── Web/ (endpoints, refusals)
├── Watchpoint.Portal.Contracts/ (the call between portal and signer)
├── Watchpoint.Portal.Signer/   (gRPC service on an isolated network; holds the signing key)
└── ui/                          (React: one page for customers and partners, one for the staff; `openapi/v1.json`)
```

## 4. Accounts and roles (T7.03)

### 4.1 Roles

| Role | Can |
|---|---|
| `customer.admin` / `customer.user` | See own organisation's sites, licences, requests; upload request files; download licences. The admin also manages the accounts of the organisation |
| `partner.admin` / `partner.user` | Same for their customers' sites (partner → customer relation), create requests on their behalf, see orders they placed. The admin manages the partner's own accounts, not those of its customers |
| `staff.sales` | Manage orders and activation codes, organisations and their accounts |
| `staff.licensing` | Review queue, approve/reject, issue, re-issue, revoke |
| `staff.admin` | Staff accounts and roles, signer key rotation workflow, settings, audit |
| `staff.viewer` | Read-only reporting |

The permissions of each role are the matrix in `Accounts/Roles.cs`. Every endpoint names one permission; an endpoint that names none
answers nobody. A person can have several roles, only those of the own kind (`customer.*`, `partner.*`, `staff.*`), and cannot change
the own roles or disable the own account. One active `staff.admin` always stays. Roles are read for every request, so a change counts
at once.

What a person may not see is answered like something that does not exist. An account that cannot be created because the address has one
elsewhere is refused without that reason (`portal.user.not_created`).

### 4.2 Sign-in

- **Customers and partners**: e-mail address and password (at least 12 characters, no other rule), then the second factor. An account is
  made by an administrator; the person sets the password with a link by e-mail (24 hours, one use; the token is behind the `#`, so no
  server sees it before it is used). "Forgot password" works the same and its answer never tells whether the account exists.
  An account gets one link in 5 minutes and five in 24 hours; the link of a reset is always sent. Only an administrator who invites
  again is told that there were too many.
  *Open*: refuse the most common passwords, with a list in the program.
- **Second factor**: mandatory for partners, and for customers when their organisation asks for it; a customer's user may turn it on by
  choice, and whoever has one always uses it. Authenticator app (RFC 6238, one step around now, no code twice) or one of ten recovery
  codes (one use each). Somebody who must have one and has none sets it up before the first sign-in ends. An administrator can reset it: that
  ends the password too, and the person starts again with a link by e-mail, so the old password alone never sets up a new one.
  When an organisation starts to ask for it, the open sessions of its people who have none end.
  The person scans a QR code, which the page draws itself, types the key into the app or opens it there with a link.
  Passkeys (WebAuthn) are not in the first version; they come together with those of the product (issue #694).
- **Staff**: only with the company's OpenID Connect provider (code flow with PKCE). The provider must say in `amr` that it checked a
  second factor. The first visit makes an account without a role; a `staff.admin` gives the roles. While there is no `staff.admin`, the
  person named in `Portal:StaffSignIn:FirstAdministrator` becomes one.
- Every refused password sign-in is the same answer. Five wrong passwords or codes lock an account for 15 minutes; a new password unlocks it.

### 4.3 Sessions

Kept in the database, 30 minutes without a request, 8 hours at most; a sign-in that is not finished lasts 10 minutes. The cookie holds a
random value of which the database has the SHA-256. A new password, a reset second factor and disabling an account or its organisation
end all sessions of the person.

### 4.4 API

| Method and path (`/api/v1`) | Permission | Description |
|---|---|---|
| `GET session` | — | Stage of the sign-in (`none`, `secondFactor`, `secondFactorSetup`, `complete`), the person and the permissions, the antiforgery token |
| `POST session`, `POST session/second-factor` | — | Password; code of the app or a recovery code |
| `POST session/second-factor/setup`, `…/confirm` | — | Secret for the app; first code → recovery codes, shown once |
| `POST session/password/forgotten`, `POST session/password` | — | Ask for a link; set the password with it |
| `GET session/staff` | — | To the company's provider |
| `DELETE session` | — | Sign out |
| `GET`/`POST organisations`, `GET`/`PUT organisations/{id}` | `ReadOrganisations` / `WriteOrganisations` | 100 a page, `after` = last id; `kind`, `search` (part of the name or reference), `reference` (the whole one). A partner is shown with its customers |
| `PUT`/`DELETE organisations/{partner}/customers/{customer}` | `WriteOrganisations` | Partner → customer relation |
| `GET`/`POST users`, `GET`/`PUT users/{id}` | `ReadUsers` / `WriteUsers` (staff accounts: `WriteStaff`) | Accounts, roles, disable |
| `POST users/{id}/invitation`, `DELETE users/{id}/second-factor` | `WriteUsers` | Send the link again; reset the second factor and the password |
| `GET audit` | `ReadAudit` | 100 lines, newest first, `before` = last id, with the names of the person or program and of the organisation |

## 5. Orders and activation codes (T7.03)

- **Order**: number of the ERP (used once; it starts with a letter or digit and has only these and `.`, `_`, `/`, `-`, up to 50, so it is safe in a CSV file), customer and partner by the company's numbers for them, licence model, `until` (last day of
  support for `perpetual`, of the term for `subscription`, of the licence for `trial`, `demo` and `nfr`; at most 10 years ahead), and its
  lines: product code, quantity, site (1 when not given, at most 100). It can have a list of countries that it is for (`countries`, two-letter
  codes with a space between them). An order is not changed: a wrong one is cancelled and entered again.
- **Product table**, kept by the staff: product code → an edition, a feature key (`int.*`, `opt.*`) or a number of device units, seats,
  mobile users, nodes or remote hosts for each piece. An order keeps the meaning that the table had when it came in. A site has at most
  one edition and each feature once. An unknown or disabled product code refuses the order.
- **Import**: `POST orders` (JSON, one order) or `POST orders/import` (CSV, RFC 4180, UTF-8, comma or semicolon; columns `order`,
  `customer`, `partner`, `model`, `until` as `yyyy-MM-dd`, `site`, `product`, `quantity` and, if wanted, `countries`, in any order). Lines with the same number are one
  order. At most 1,000 lines. All orders are taken or none; the refusal names every wrong line and its field (`lines`).
- **Service account**: the token of a program such as the ERP (`Authorization: Bearer`, shown once, kept as SHA-256). It can bring
  orders and nothing else; it gets the activation codes in the answer. A `staff.admin` makes and ends it.
- **Activation code**, one for each site of an order: 20 characters of Crockford's base32 in groups (`XXXXX-XXXXX-XXXXX-XXXXX`), the last
  one a check that finds every single wrong character and every two that changed places. Small letters, spaces, `O` for 0 and `I` or `L`
  for 1 are accepted. It is shown once and kept as SHA-256 with its last group; a lost one is replaced, which ends the old one.
- **Use**: the first installation that sends the code has it, and the code stays good for the later requests of that installation only. The
  code of a cancelled order is good for nothing; a licence that was issued stays until it is revoked (§7).

| Method and path (`/api/v1`) | Permission | Description |
|---|---|---|
| `GET`/`PUT products` | `WriteOrders` | Product table; `PUT` adds or changes one code |
| `GET orders`, `GET orders/{id}` | `ReadOrders` | 100 a page, newest first, `after` = last id; `search` (part of the number or of the customer's name); a partner sees the orders it placed, never a code |
| `POST orders`, `POST orders/import` | `ImportOrders` | One order as JSON; a CSV file. The answer has the codes |
| `POST orders/{id}/cancel` | `WriteOrders` | Ends its codes |
| `POST orders/{id}/sites/{number}/code` | `WriteOrders` | A new code in place of a lost one |
| `GET`/`POST service-accounts`, `DELETE service-accounts/{id}` | `WriteSettings` | Tokens of programs |

## 6. Requests intake and review (T7.03)

### 6.1 Intake

- **Online**: the site sends its signed `.wprq` (LIC §8) to `POST /api/v1/requests`. **Offline**: a customer or partner uploads the same file.
  Both take the same way, except that a person uploads only for a customer they see.
- The signature is verified with the key in the file, then every field is read: an unknown or missing one, a wrong type or a length without
  sense refuses the file (`portal.request.invalid`). At most 256 KiB, 64 nodes and 200 feature keys.
- A first request (`activation`) needs an activation code. The other kinds need an installation that the portal knows, and a code only when
  the site has a new order. An installation belongs to the customer of its first code; a code of another customer does not change that.
- An unknown, used, cancelled or foreign code, an unknown installation and a customer that the person does not see are **one refusal**
  (`portal.request.refused`), without a reason and after the same queries, so that nobody learns what others have. The code is used in the
  transaction that stores the request.
- The same request again (`requestId`, text and key) gets the same answer: a site sends it again when the answer was lost. The same id with
  another text or key is refused.
- The key of the first request is the installation's **registered key**. A request with another one is stored and flagged (§6.2); the
  registered key changes only with the approval of a person (§6.3).
- Limits: 30 requests an hour for each address (`Portal:SiteRequestsPerHour`); for each installation 5 open ones and 10 a day
  (`portal.request.too_many`). Requests with another key have limits of their own, so nobody can use up those of a site.

### 6.2 Anomaly detection (shown to reviewers; never auto-rejects)

Computed when somebody of the staff reads the request; customers and partners never see them.

| Check | Shown when |
|---|---|
| `usageAboveOrder` | The site uses more units, seats, nodes or hosts, or other features, than the chosen lines give (before the choice: the lines that the installation has). What a site did not know and left out (LIC §8) is not above anything |
| `hardwareElsewhere` | Three of the five hashes of a node (the product's own rule) are in an approved or issued request of another installation; with its id |
| `manyRehosts` | More than two moves to other hardware in 12 months, this one included |
| `countryNotInOrder` | The site says a country that is not in the order's list, when the order has one |
| `severalAddresses` | The check-ins that are kept came from more than one address |
| `oldVersion` | The version is below `Portal:OldestVersion` |
| `otherKey` | The key is not the registered one; approving registers it (§6.3) |

A request does not say whether a site runs in a container, so there is no check of it.

Flags of an installation (T7.03): `RequestWithOtherKey` (with: whether the hardware is that of the last request with the registered key),
`CheckInWithOtherKey` and `CheckInsTooOften` (§8). One of each kind waits at a time. A flag never changes an answer by itself: a person sees
its reason and decides. It is closed with a remark (500 characters), which is kept. Whether an installation runs twice is a decision of its own,
with a remark in the audit; from then on its check-ins say `duplicate`, until somebody takes it back.

### 6.3 Review workflow

`submitted → inReview → approved | rejected | needsCorrection`, and `approved → issued` (§7). A request that is rejected or needs a correction
is over; the site sends a new one.

- Somebody of `staff.licensing` takes a request (`assign`), also over from a colleague. Every change names the revision that the person saw; when
  another one was faster the answer is `portal.conflict` and nothing changed. Every change is in the audit.
- **Approving** chooses the lines of the orders that the licence is made of: lines of orders of that customer that are not cancelled, from
  parts that no other installation has. Together they have exactly one edition; its quotas and what was bought on top are added up. The parts
  belong to the installation from then on, as if it had used their codes.
- **Nobody approves their own work**: not whoever entered the order, replaced one of its codes or changed it otherwise (read from the audit), and
  not whoever uploaded the request (`portal.request.own_order`).
- **Two people**: when the licence has more device units than `Portal:SecondApprovalAbove`, a second person approves the same lines. Other lines
  start again with that person as the first. The first approval counts only while that person is active and may review; otherwise the next
  one is the first.
- **New key**: approving a request with a key that is not the registered one registers it, and the old one is over. Everybody who approves
  confirms that apart (`registerNewKey`), otherwise the answer is `portal.request.key_not_confirmed`.
- **Rejecting** and asking for a correction need a message (2,000 characters), which the site shows.
- **Comments**: one thread for the customer, the partner and the team. Notes of the team are apart (`internal`) and never in an answer to others;
  they see that a comment is from the team, not from whom. No answer has the activation code.

| Method and path (`/api/v1`) | Permission | Description |
|---|---|---|
| `GET requests` | `ReadRequests` | 100 a page in the order of arrival, or with `newest=true` the newest first; `status`, `installation`, `open=true` (what waits for the team), `mine=true` (of these, what the reader took), `after` = last id |
| `GET requests/{id}/review` | `ReadRequests` | The request and the thread; for the staff also who works on it, the checks and the lines |
| `POST requests/{id}/comments` | `CreateRequests` or `ReviewRequests` | `{ text, internal }` |
| `POST requests/{id}/assign`, `…/approve`, `…/reject`, `…/correction` | `ReviewRequests` | `{ revision }` with `lines`, `type` and `registerNewKey`, or `message` |
| `GET installations`, `GET installations/{id}` | `ReadSites` | 100 a page, `after` = last id; each with its newest licence (edition, model, end, quotas, taken back or not), for the staff with the number of open flags |
| `PUT installations/{id}/duplicate` | `ReviewRequests` | `{ duplicate, remark }` |
| `GET flags`, `POST flags/{id}/close` | `ReviewRequests` | The open flags with their reason; `{ remark }` |

## 7. Issuance and signer (T7.03)

**The licence.** `LicenceBuilder` makes the payload when the request is approved, and it is kept word for word (`licence_drafts`):

- The first licence of an installation gets a number `LIC-<year>-<9 random digits>` and version 1; the next ones keep the number and take the
  next version, also while the one before is not signed yet and after it was taken back. So an installation never has two numbers, and its present
  licence is the one with the highest version, everywhere: in the list of sites and in the answer to a check-in.
- Customer and site from the request and its installation, partner from the order that has the edition, nodes with their footprints and the keys of their chips (LIC §5.4) from the
  request, quotas and features from the chosen lines (§6.3).
- **What it replaces** (`replaces`, LIC §4): the licence that the request names as the present one (`currentLicenceId`), when it has another number and the portal issued it to the same
  customer, with what that one replaced; and what the version before replaced. So a site that was installed anew, and has another installation id, does not keep two licences. Nobody
  types it; the reviewer sees it in the draft. At most 100.
- The chosen orders have one model (`portal.request.models_differ`); the latest `until` counts: `supportUntil` for perpetual, the end of that day
  (UTC) as `termEnd` for a subscription and `expiresAt` for the others. A term that is over is refused (`portal.request.term_over`).
  An order's `until` is at most 10 years away.
- `constraints.countries`: what every chosen order with a list allows; `null` when none has a list.
- **Type**: the reviewer chooses `hardwareBound` (when nothing is said) or `onlineValidated`; the second person chooses the same (§6.3).
- The reviewer sees the draft and what differs from the current licence before approving (`draft`), and afterwards in the review.

**Issuing.** With the last approval the portal asks the signer, checks the answer as the product does, with the product's own embedded keys and not
with a key from the signer, and then stores the licence and sets `issued` in one transaction. A licence that the product would refuse is never
stored (`portal.signer.not_verified`). Is the signer away, the request stays `approved` and the staff tries again with the same content
(`portal.signer.unavailable`), so a request has one licence at most. Whoever uploaded the request gets an e-mail (en, fr, ar).

**Signer** (`Watchpoint.Portal.Signer`), a process of its own on a network of its own:

- gRPC with the one call `Sign(payload, keyId)` (`Watchpoint.Portal.Contracts/signer.proto`), over TLS with certificates on both sides. Each side
  knows the SHA-256 fingerprint of the other's certificate; names and authorities do not count.
- It does not trust the portal. Its **policy** takes only canonical JSON without unknown fields, with every field that a licence needs, in `replaces` only numbers of other licences, `issuedAt` not
  in the future (5 minutes), and support, term or expiry at most 10 years after it.
- It writes every signature to a **file** that only grows (time, key, number, version, SHA-256 of the payload), on the disk before the answer goes
  out. From this file it refuses another content under a number and version that it signed before, also after a restart, and more than
  `Signer:SignaturesPerHour`; both are critical events. Back the file up; a signer that starts without it warns.
- After the portal's database was put back from an older copy, a version can be used up already: the portal then takes the next one.

**Keys.** The private key is only in the signer: never in the portal, its database, the repository, CI or an image.

- **Production signs with an HSM or a hardware token** through PKCS#11. The label of the key is the key id; a key that can be read out in plain is refused.
  Its backup is an encrypted copy in a second device.
- **A key file** is for tests and for setting up: split in three shares, each encrypted with the passphrase of one person, two open it
  (`Watchpoint.Portal.Signer make-key <key id> <file>`). A signer in production refuses it, and it is in production unless `ASPNETCORE_ENVIRONMENT`
  says otherwise.
- **Rotation**: the public half of a new key is in a release of the product before `Portal:Signer:KeyId` names it. Old keys stay good for what they signed.

Which devices do Ed25519 through PKCS#11, from the makers' documents (December 2026; none was tried yet, the tests use SoftHSM 2.6):

| Device | Ed25519 | Notes |
|---|---|---|
| YubiHSM 2 (USB) | yes, `CKM_EDDSA` ([data sheet](https://docs.yubico.com/hardware/yubihsm-2/datasheet/_static/YubiHSM_2_Technical_Data_Sheet.pdf)) | About 650 USD in the [maker's shop](https://www.yubico.com/product/yubihsm-2-series/yubihsm-2/). Signs at most [2,019 bytes](https://developers.yubico.com/YubiHSM2/Releases/Known_issues.html): a licence with 3 nodes has about 1,750 and one with 4 about 2,050, so 4 nodes do not fit |
| Thales Luna 7 | yes, `CKM_EDDSA` ([mechanism](https://thalesdocs.com/gphsm/luna/7/docs/network/Content/sdk/mechanisms/CKM_EDDSA.htm)) | Price on request |
| AWS CloudHSM | yes, with a mechanism number of its own (`Signer:Pkcs11:Mechanism`), only `hsm2m.medium` outside FIPS mode ([mechanisms](https://docs.aws.amazon.com/cloudhsm/latest/userguide/pkcs11-mechanisms.html)) | At most 16,000 bytes; paid by the hour |
| Nitrokey HSM 2, SmartCard-HSM | [no](https://support.nitrokey.com/t/ed25519-support-with-pkcs11-tool/4850) | |

**Taking back** (`revoke`, with a reason): all versions of the number. The next check-in says `revoked` (the site treats it as missing after its grace),
and the portal hands the file out no more. A site that never checks in is not reached.

| Method and path (`/api/v1`) | Permission | Description |
|---|---|---|
| `POST requests/{id}/draft` | `ReviewRequests` | `{ lines, type }` → the licence that they give and what differs; changes nothing |
| `POST requests/{id}/issue` | `IssueLicences` | Asks the signer again for an approved request |
| `GET licences` | `ReadLicences` | 100 a page, the newest version of a number first, or with `newest=true` what was issued last first; `installation`, `after` and `version` of the last line |
| `GET licences/{number}/{version}/file` | `ReadLicences` | The `.wplic` |
| `POST licences/{number}/revoke` | `IssueLicences` | `{ reason }` |

## 8. Site-facing API and check-in (T7.03)

| Method and path | Auth | Description |
|---|---|---|
| `POST /api/v1/requests` | signature in the body | The `.wprq` (§6.1) → `{ requestId, status }` |
| `GET /api/v1/requests/{id}` | the random id | `{ status, licence?, message? }`: `licence` when `issued`, `message` when `rejected` or `needsCorrection`; 404 for every id that is not there |
| `POST /api/v1/requests/upload` | `CreateRequests` | The same file from a person |
| `POST /api/v1/checkin` | signature in the body | `{ installationId, licenceId, version, sentAt, nonce, usage, nodePublicKey, signature }` (LIC §9) → the signed answer `{ format, keyId, installationId, licenceId, version, sentAt, nonce, licence, revoked, duplicate, signature }` |
| `GET /api/v1/time` | none | `{ time }`, to compare with the site's clock |

- These endpoints (but the upload) take no cookie and need no antiforgery token. Whoever knows the id of a request can read its answer;
  the licence in it is good for its installation only.
- A **check-in** has at most 16 KiB and counts only with the registered key, `sentAt` at most 5 minutes from the portal's time
  (`portal.checkIn.clock`) and later than the last one, and for a licence version that was issued to the installation. Anything else is
  `portal.checkIn.refused`, without a reason. At most 24 a day for each installation.
- **The answer is signed and belongs to one question** (LIC §9): it repeats the fields of the question. The key is `Portal:CheckIn:Key`, in the portal and
  not in the signer, because a machine answers whoever asks; it is not a key of licences, and the product keeps the two in different lists. Whoever takes over the portal can give
  wrong answers to check-ins, but makes no licence. Without the key, or when the product in this build does not accept it, every check-in is answered with 503
  (`portal.checkIn.unavailable`) and none is counted: the site tries again. **Rotation** as with the signer's key (§7): the public half first, in a release.
- Stored: time, version, the counts and the address, the last 30 for each installation.
- The answer has the current licence when the site has another version; `revoked` when the current one is; `duplicate` only after a person
  decided so.
- **Two machines with one id** (LPT-U-049): a second key is the flag `CheckInWithOtherKey`. A copied machine has the same key, so the
  same licence that comes within 12 hours of its last check-in three times in 7 days is the flag `CheckInsTooOften`. A site checks in every 24
  hours, a cluster once (one node at a time holds the lease, LIC §9), and sooner only when an answer was lost.

### 8.1 Push relay (T10.02)

- `POST /api/v1/installations/{id}/push-code` (`ReadLicences`) → `{ code, expiresAt }`: the code with which the site registers with the push relay
  (PSH §3.1), good for 7 days and for this installation only, because it names its key. `portal.push.no_licence` without a licence that is
  valid, `portal.push.unavailable` without a key. The audit has who made one for which installation, not the code.
- The site's page offers the code only where there can be one (`pushCode` of the installation). Without `Portal:PushRelay:Key` nobody sees anything of it.
- **The key** is used for nothing else: it makes no licence and answers no check-in. `Watchpoint.Portal push-key` prints its public half for the
  settings of the relay (`PushRelay:RegistrationKeys`). Rotation: the new public half beside the old one first, then the portal, and the old
  one goes after 7 days.
- **A licence that was taken back** is told to the relay at once (PSH §3.9), and every ten minutes again until the relay has answered, also after a
  restart. Taking it back does not wait for that, and a licence that the relay refuses (6055) does not hold up the others.

## 9. Portal UI (T7.04)

### 9.1 Frame

- **Two pages**: `/` for customers and partners, `/staff` for the staff. Each has its own program, and the build fails when one can load
  the code of the other, so a customer never gets the staff's. Who opens the wrong one is sent to the right one. What a person may do
  is decided by the server for every call; the pages only hide what would be refused.
- The portal serves them itself, without a sign-in: files below `/assets` have the hash of their content in the name and are kept for a year,
  everything else is asked for again. An unknown address below `/api`, `/health` and `/assets` is 404, any other is one of the two pages.
- **Content policy**: only files of the portal itself, no `unsafe-inline` and no `unsafe-eval`. A control that puts a `<style>` into the page
  (some dialogs and toasts do) does not work here, so forms are pages of their own.
- **Texts** in en, fr and ar (right to left) from `src/portal/ui/locales`; the build fails when texts of the product get in, because the
  portal is public. The first visit takes the language of the browser, later ones the language that the person chose.
- **Types** come from `openapi/v1.json`, which a test compares with the running portal (`PORTAL_UPDATE_OPENAPI=1` writes it anew), and
  then `pnpm gen:api`.
- The token of a link for a password leaves the address of the browser at once. When a session ends, everything that was loaded is forgotten.
- `build.sh` builds the pages and puts them into the portal's image.

### 9.2 Areas

- **Customer/partner area**: sites list (state of the licence, its end or that of the support, last
  check-in), site page (licence with its quotas, all licences with download, requests), requests with states, the message of the
  team and comments, upload `.wprq`, orders (partners; of a code only its last characters), the own e-mails, language en/fr/ar (RTL).
  A licence "ends soon" from 90 days before, and its last day (UTC) still counts. A perpetual one stays valid when its support ends.
  A licence that was taken back has no download. A customer sees no orders and, as it has only its own sites, no names of customers.
- **Licensing team area**: review queue (the oldest first; what waits, what the person took, or one state; who took it; until when to decide,
  `Portal:ReviewWithinHours`), request page (the checks of §6.2 first; what the site uses next to what it has and would get; the lines of
  the orders to choose from, with the parts that the site has already chosen, and the draft with its differences and "4/5 parts are the same"
  for every change; approve, reject or ask for a correction with a message; the second person starts with the lines of the first), a comment
  is a note of the team until the person decides otherwise, licences (what was issued last first), taking back on a page of its own, notices (the
  flags of §6.2) and whether a site runs twice.
- **Sales and administration**, for the staff with the permission of §4.4 and §5; who only reads gets the same pages without the changes.
  Orders are entered line by line or imported as a file, and a refusal names each wrong line. The codes are shown on the page after that,
  and only there, with a button that keeps them in a CSV file (`order`, `site`, `code`). A new code and the end of an order are asked twice.
  Customers and partners are found by name or reference; a page of each has its data, its people and, of a partner, its customers. The
  product table, the programs with a token (shown once) and the record are pages of their own; the record shows its details as they were
  written.
- **Reminders**: 90, 30 and 7 days before the subscription or the support of a site's present licence ends, the administrators of the customer
  and of its partners get an e-mail, one for all the sites that a person is told about. Each step goes out once for each licence; the portal
  looks every hour, not before 6:00 UTC, and tries again what failed. A site that comes late gets only the step that it is in. Trials,
  demonstrations and the like have no reminder. Everybody turns these e-mails, and those that a licence is ready, off on their account page.
- **Renewal without a new request**: the button on the site's page makes a request of the team with what the site sent for its present licence,
  hardware included. It is reviewed, approved and signed as any other (§6.3, §7), with the lines of the renewal order, which leads to
  the site from then on. The administrators of the customer and its partners get an e-mail; a site that contacts the portal gets the licence with its next
  check-in. Not while another request of the site waits, and not when its present licence was taken back. When the hardware or the use changed, the site sends a request.
- **Reports**, for all of the staff: the licences in use by edition, version of the product and country (a subscription that is over is
  not in use; a perpetual licence is, also without support), the sites that end within 7, 30 or 90 days, and for twelve months (UTC) the requests received,
  approved, and rejected or returned, with the median of the time to decide. The version of a site is that of its last request.

| Method and path (`/api/v1`) | Permission | Description |
|---|---|---|
| `POST installations/{id}/renewal` | `ReviewRequests` | Starts a renewal → `requestId`; `portal.request.waiting` while a request of the site waits |
| `GET reports` | `ReadReports` | The figures |
| `GET reports/renewals` | `ReadReports` | What ends within `days` (0–366, otherwise 90), the next first; 100 a page, `after` = last installation |
| `GET`/`PUT notifications` | `ReadSites` | `{ renewals, licences }`: the e-mails of the person who asks; not for the staff |

## 10. Security

- Two database logins: `migrate` runs as the owner; the portal's own login cannot change the structure and can only add to and read the
  audit. The portal refuses to start with a login that could change it. An audit line is saved in the transaction of its change.
- Requests per minute and address are limited (300, sign-in 10; an IPv6 /64 counts as one address); `X-Forwarded-For` is believed only
  from `Portal:KnownProxies`. A request is at most 256 KiB; a request with an unknown field, for
  another host name or without https is refused.
- Logs hold no names, addresses, passwords or codes, and requests are not logged.
- OWASP ASVS L2 target; CSRF protection for the UI (cookie
  auth + antiforgery); strict CSP; all staff actions audited (who, what, request, licence
  version); database backups encrypted; signer isolated and unreachable from the internet.
- Licence documents contain no personal data beyond organisation names.
- Data protection: customer contacts' personal data managed under the company's privacy policy
  (export/erase tools for accounts).

### 10.1 Containers

`src/portal/container`: `Dockerfile` (targets `portal` and `signer`), `build.sh`, `prepare.sh`, `compose.yaml`, examples of the settings and of the
proxy. How to run it: `docs/operations/licensing-portal.md`.

- Base image without shell, pinned by digest; user 1654, read-only file system, no capabilities. What a program keeps is in `/data`.
- Three networks: `front` (portal; the proxy comes through its gateway, the only known proxy), `database` and `signing` without a way out. The
  portal listens on 127.0.0.1 only, the signer on no port of the machine.
- **Secrets are files** in `/run/secrets`, each named like its setting (`Portal__Mail__Password`); this holds for portal, `migrate` and signer. None
  is in an environment variable or in an image.
- `migrate` runs as the owner of the database, creates the portal's login the first time, and ends before the portal starts.
- Health check: the program with the argument `ready`. The portal asks its own `/health/ready`; the signer only connects to its port, which is open
  once key, certificate and signature file are there.
- The portal's images have no setting that adds a key. The container tests put a program of their own into the portal's container instead
  (`tests/portal/Watchpoint.Portal.TestHost`).

## 11. Observability

| EventId | Level | Message |
|---|---|---|
| 6000 | Information | Request {RequestId} ({Kind}) received by {Channel} |
| 6010 | Information | Request {RequestId} approved by {UserId} |
| 6011 | Information | Request {RequestId} rejected or returned by {UserId} |
| 6012 | Information | Request {RequestId}: licence {LicenceId} v{Version} issued |
| 6013 | Information | Licence {LicenceId} revoked by {UserId} |
| 6014 | Information | The push relay knows that licence {LicenceId} was taken back |
| 6020 | Warning | Anomaly {Anomaly} on request {RequestId} |
| 6030 | Warning | Flag {Kind} on installation {InstallationId} |
| 6031 | Warning | No check-in is answered: no key for answers is set (Portal:CheckIn) |
| 6032 | Critical | No check-in is answered: the product does not accept the key {KeyId} |
| 6040 | Information | Signer signed payload {PayloadHash} with key {KeyId} |
| 6041 | Information | User {UserId} signed in |
| 6042 | Warning | A sign-in was refused at the step {Step} |
| 6043 | Warning | A staff sign-in was refused: the provider names no person or no second factor |
| 6044 | Warning | An e-mail ({Kind}) was not sent: no mail server is set, or too many are waiting |
| 6045 | Warning | An e-mail was not sent: {Error} |
| 6046 | Warning | The signer did not sign the licence of request {RequestId}: {Reason} |
| 6047 | Critical | The licence of request {RequestId} signed with key {KeyId} is refused by the product's own check: {Code} |
| 6048 | Warning | The reminders before the end of licences were not all sent: {Error} |
| 6050 | Warning | Signer refused a payload: {Field} |
| 6051 | Critical | Signer refused another content for {LicenceId} v{Version}, which it signed before |
| 6052 | Critical | Signer refused to sign: more than {Limit} signatures in an hour |
| 6053 | Warning | Signer started with a new signature file. After the first start this means that the old one is missing: stop and put it back |
| 6054 | Warning | The push relay was not told which licences were taken back; it is tried again: {Error} |
| 6055 | Warning | The push relay refused to hear that licence {LicenceId} was taken back ({Status}); it is tried again |

Health: `/health/live`, `/health/ready` (the database answers).

With `Portal:Telemetry:Endpoint` the portal sends metrics and traces with OTLP (gRPC); without it nothing leaves. Besides those of ASP.NET Core and
the runtime:

| Metric | What |
|---|---|
| `portal.requests` {status} | Requests that reached a status |
| `portal.review.duration` {status} | Hours from the arrival to the decision |
| `portal.signer.answers` {code} | Answers of the signer, with the code of gRPC |
| `portal.mails.not_sent` | E-mails that were not sent |

No name, address, id, query or path is in them: a trace has the pattern of the path, because the id of a request opens its answer (§8). The
signer sends nothing.

## 12. Tests

| Id | Test |
|---|---|
| LPT-U-001…008 | Accounts and roles: permissions matrix (001), every endpoint asks for one (002), partner→customer visibility (003), MFA enforcement (004, 005), session timeouts (006), changes that count at once (007), refusals and locking (008) |
| LPT-U-009…015 | Orders: model validation, ERP CSV/JSON import with product mapping, activation code format/check digit, consumption rules |
| LPT-U-016…022 | Intake: online request validation, `.wprq` signature verification, activation code ownership, consumed code refusal, rate limit |
| LPT-U-023…030 | What the lines of orders give, with which a request is compared (023); each check of §6.2: `usageAboveOrder`, `countryNotInOrder`, `oldVersion`, `otherKey`, `severalAddresses` (024), `hardwareElsewhere` (025), `manyRehosts` (026). 027…030 are free: there is no other check |
| LPT-U-031…036 | Review workflow states, comments vs internal notes, assignment, second approval threshold |
| LPT-U-037…042 | Licence builder: payload from order + request + previous licence; version increments; edition defaults; dates per model |
| LPT-U-043…046 | Signer: policy checks, PKCS#11 (SoftHSM2 in tests), key file with 2-of-3 shares, audit log |
| LPT-U-047 | Revocation delivered at poll/check-in: LPT-U-093 and LPT-U-103 |
| LPT-U-048 | Site API node signature verification and timestamp skew (5 min) |
| LPT-U-049 | Check-in duplicate detection |
| LPT-U-050 | Shared `Licensing.Format` round trip: portal-signed licence verified by the product validator |
| LPT-U-051…058 | Customer/partner UI: sites, site page, licence download, request upload, comments, language/RTL |
| LPT-U-059…066 | Licensing team UI: queue filters/SLA, comparison table, anomaly display, draft diff, approve/reject flows, second approval |
| LPT-I-001 | Full stack in docker compose (portal, signer with SoftHSM2, PostgreSQL, Mailpit) |
| LPT-I-002 | Online activation against the containers with the code that a node uses (`Licensing.Format`); a whole node does it in E-060 (T7.05) |
| LPT-I-003 | Offline file round trip |
| LPT-I-004 | Rehost with 3/5 footprint changes flagged and approved |
| LPT-I-005 | Online-validated check-ins and duplicate detection |
| LPT-I-006 | Signer unreachable → issuance fails cleanly, request stays approved-not-issued, retry |
| LPT-I-007 | Renewal issuance and site auto-download |
| LPT-I-008 | Security: OWASP ZAP baseline scan (free) on the UI/API, no finding of risk medium or high. ZAP and its rules have fixed versions: it does not bring itself up to date (`-silent`); a newer version is taken by a change here |
| LPT-I-009 | Database, keys and signature file come back from copies on new volumes, with the commands of the operator's page; no number is used twice |
| LPT-I-010 | Load: 1,000 check-ins/min |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T7.03 | §4–§8, §10–§11 | LPT-U-001…LPT-U-050, LPT-I-001…LPT-I-010 |
| T7.04 | §9 | LPT-U-051…LPT-U-070, LPT-I-011 |

## 14. Settings

| Key | Default |
|---|---|
| `ConnectionStrings:Portal` | The portal's own login |
| `ConnectionStrings:PortalOwner` | The owner, for `Watchpoint.Portal migrate` only |
| `Portal:PublicUrl` | Required, `https`: the address people open |
| `Portal:KeysFolder` | Required outside development: the keys that protect cookies and second factors; only the portal may read the folder; back it up apart from the database |
| `Portal:KnownProxies` | None. The addresses of the proxies in front; needed when a proxy ends TLS |
| `Portal:RequestsPerMinute`, `Portal:SignInsPerMinute` | 300, 10 |
| `Portal:SiteRequestsPerHour` | 30 |
| `Portal:SecondApprovalAbove` | None: one person approves |
| `Portal:ReviewWithinHours` | 48: a request that waits longer for a decision is shown as late in the queue |
| `Portal:OldestVersion` | None: no check |
| `Portal:Signer:Address`, `KeyId` | None: approved requests wait. The key that signs now |
| `Portal:Signer:ServerFingerprint`, `Certificate`, `CertificateKey` | The SHA-256 fingerprint of the signer's certificate (hex); the portal's own certificate and key (PEM files) |
| `Portal:CheckIn:KeyId`, `Key` | None: no check-in is answered (§8). The id under which the product knows the key, and the private key (base64, 32 bytes; a secret) |
| `Portal:PushRelay:KeyId`, `Key` | None: no site gets a code for messages to phones (§8.1). The id under which the relay knows the key, and the private key (base64, 32 bytes; a secret) |
| `Portal:PushRelay:Address` | None: the relay is not told of licences that were taken back. Its address, `https` |
| `Portal:StaffSignIn:Authority`, `ClientId`, `ClientSecret` | None: no staff sign-in |
| `Portal:StaffSignIn:SecondFactorMethods` | `mfa` (values of `amr`) |
| `Portal:StaffSignIn:FirstAdministrator` | None (the `sub` of a person) |
| `Portal:Telemetry:Endpoint` | None: nothing is sent |
| `Portal:Mail:Host`, `Port`, `User`, `Password`, `From` | None: no e-mail is sent; port 587. Always encrypted |

The signer:

| Key | Default |
|---|---|
| `Signer:Port` | 8443 |
| `Signer:Certificate`, `Signer:CertificateKey` | Required: PEM files |
| `Signer:Clients` | Required: the SHA-256 fingerprints of the certificates that may ask (hex) |
| `Signer:SignatureFile` | Required |
| `Signer:SignaturesPerHour` | 60 |
| `Signer:Pkcs11:Library`, `TokenLabel`, `Pin`, `Mechanism` | None; the mechanism is `CKM_EDDSA` (4183) |
| `Signer:KeyFile:Path`, `Passphrases` | None; refused in production |

## 15. Error codes

Problem details with `code`; the portal's pages translate them (en, fr, ar; T7.04): `portal.signIn.refused`,
`portal.secondFactor.not_open`, `portal.secondFactor.code_wrong`, `portal.password.link_invalid`, `portal.password.too_weak`,
`portal.not_found`, `portal.invalid`, `portal.csrf`, `portal.user.not_created`, `portal.user.own_account`, `portal.user.too_many_links`,
`portal.role.not_allowed`, `portal.role.last_administrator`, `portal.organisation.reference_in_use`,
`portal.conflict`, `portal.request.invalid`, `portal.request.refused`, `portal.request.too_many`, `portal.request.lines_invalid`,
`portal.request.own_order`, `portal.request.key_not_confirmed`, `portal.request.models_differ`, `portal.request.waiting`, `portal.request.term_over`,
`portal.signer.unavailable`, `portal.signer.refused`, `portal.signer.not_verified`, `portal.forbidden`, `portal.checkIn.invalid`,
`portal.checkIn.clock`, `portal.checkIn.refused`, `portal.push.unavailable`, `portal.push.no_licence`, `portal.order.invalid`, `portal.order.csv_invalid` (the last two with `lines`: `line` and `what`).
