# The CSMS's web payment page – concept

Drafted on 5 December 2026; **Phases 1–4 are largely built** (see section 10 for
what is implemented: standalone server on port 2353, TOTP check, sessions,
FakePSP, settlement without energy interpolation, OCPP 2.1 & 1.6,
`SetDefaultTariff`, `ChangeTransactionTariff` and OCMF/Chargy receipts). Still
open: a real PSP adapter (E6), e-mail/PDF receipts (E7), and the remaining legal
checks in section 12 (LSV § 4 and the full AFIR Art. 5 wording).

## 1. Where things stand

### What the ChargingStation can do today

- **A display server of its own.** `KioskHTTPAPI` runs on a port of its own
  (2349; `--no-kiosk` switches it off). It has no sign-in and no cookie, and
  it can be bound to a different address than the administration. The
  reasoning is in
  `libs/ChargingStation/ChargingStation/HTTPAPI/KioskHTTPAPI.cs`: the
  separation is a property of the deployment. A port scan can check it, a
  code review cannot. Page and API come from the same bundle, through a
  second entry point (`kiosk.html`).
- **The TOTP URL as a QR code.** `ChargingStation.Kiosk.cs` (`WebPaymentURL`)
  works the URL out afresh on every request, from the `urlTemplate` in the
  `webPayments` section of the configuration file. The station fills in
  `{evseId}`, Hermod's `TOTPGenerator` fills in `{totp}`. A QR code is only
  made for an EVSE that is free.
- **The shared secret lives only in the file.** `WebPaymentsConfiguration`
  is never read or written over HTTP. Validity, length and limits are those
  of OCPP 2.1's `WebPaymentsCtrlr`.
- **Checked on the station.** `TryStartWebPayment` compares against the
  previous, the current and the next password in constant time, and then
  starts an `AdHoc` session. It can only be reached through the
  administrative API, behind a sign-in
  (`POST /api/v1/sessions/webpayment`). It is a stand-in for the test bench,
  not a way to pay.

### What the CSMS has today

- The web interface on 2351 (an SPA with a single entry point, see
  `Frontend/webpack.config.js`) and the station server on 2352.
- The OCPI endpoints as a CPO, with locations, EVSEs and **tariffs**.
  `StationsAtLocations` maps a station's OCPP identity to a location and,
  from there, to the public EVSE IDs (`CS001-1`).
- The status flow station → OCPI, and `UNLOCK_CONNECTOR` → OCPP.

**Everything web payment needs is missing:** a public server, a TOTP check,
a payment provider, and a remote start (`RequestStartTransaction`) and stop
from the CSMS. On the station, the bridge from OCPP `RequestStartTransaction`
and `NotifyWebPaymentStarted` to its kiosk sessions is missing. Today the
`TestChargingStationNode` from WWCP_OCPP answers both on its own, and the
ChargingStation's display and session list never hear of it.

**So the answer to the question is: no, the CSMS does not have a web
payment server of its own yet.**

## 2. Goal

Whoever scans the QR code at a charging point lands on a page of the CSMS.
That page checks the TOTP URL **first**. Then it shows one of two views:

1. **"Does not work"**: the code has expired, is wrong or unknown, the
   charging point is occupied or out of order, or the station cannot be
   reached.
2. **Charging**: the station and EVSE with the public EVSE ID and the
   location, the **ad hoc tariff that applies right now**, a way to pay, and
   start/stop. While charging it shows progress and the cost so far; after
   the end, a receipt.

## 3. Architecture: a third server in the CSMS

The reasoning follows that of the kiosk. The page is public, has no sign-in
and is opened by any phone. It must not share an origin with the
administration.

| Port | Server                     | Who                        | Sign-in                          |
|------|----------------------------|----------------------------|----------------------------------|
| 2351 | Web interface + `/api`     | the operator               | yes                              |
| 2352 | Station server (OCPP WS)   | charging stations          | yes (Basic/TOTP/TLS)             |
| 2353 | **Web payment** (new)      | anybody with a QR code     | no; a capability token per session |

- **Standalone.** Its own `HTTPServer` and its own `WebPaymentHTTPAPI`, its
  own address and port (2353 proposed; it is free). `--no-webpayment`
  switches it off, as `--no-kiosk` does on the station. It runs in the same
  process, uses the same CSMS object and the same log (tag `webpayment`).
- **Behind TLS in production.** Either through a reverse proxy or through
  Hermod's TLS with a certificate of its own. The public base URL
  (`https://pay.example.org`) is in the configuration, because the stations'
  template needs it.
- **Frontend.** A second entry point `pay.html` / `pay.ts` in the CSMS
  bundle, as `kiosk.html` is for the station. The assets are shared, the
  page is not. A strict CSP with no inline scripts and no `style=`. Only the
  CSMS's own `webpack.config.js` changes; shared files under `@node` stay
  untouched.
- **No administration cookie, no administration route.** The server knows
  only the routes in section 6.

## 4. URL and TOTP check

### Shape of the URL

```
https://pay.example.org/p/{payId}/{evseId}?totp={totp}
```

- **`{payId}` is not the station's OCPP identity.** The identity is also
  the login name at the station server. On a QR code, every passer-by would
  hold half of the credentials. `payId` is a public name instead, such as
  the EVSE ID prefix from OCPI (`DE*GEF*E0001`) or a random short name. The
  CSMS maps it to the station.
- The station fills in `{evseId}` (exists). Today `{payId}` is written
  literally into each station's template, as long as the station has no
  placeholder of its own for it (decision E3).
- The station makes the TOTP for `{totp}` as it does now.

### Order of the checks on the server

1. **Rate limiting** per source IP and per `payId`, with the rate limiters
   from WWCP_Node. Whoever guesses too often gets `429` and the "does not
   work" page.
2. **Resolve `payId`.** Unknown gets the same answer as a wrong code. There
   is no oracle telling which stations exist.
3. **Check the TOTP**: the window previous/current/next, compared with
   `FixedTimeEquals`. This is the same logic as `IsOneOfOurPasswords`. It
   moves into a shared helper (WWCP_OCPP or Hermod), so that station and
   CSMS do not keep two versions of it.
4. **The EVSE's state, from the CSMS**: is the station connected? Is the
   EVSE `Available`? No reservation, no payment session running or under
   way?
5. Only then does the charging view appear.

### Binding to the EVSE

Today the TOTP depends only on the station's secret and the time. Whoever
scans at EVSE 1 can change `{evseId}` in the URL to 2, and the code stays
valid. The comment in `WebPaymentURL` ("one outlet's code must not start a
charge at the one beside it") asks for more than the arithmetic delivers.
**Proposal:** a key per EVSE, `HMAC-SHA256(sharedSecret, payId "|"
evseId)`. Both sides can derive it without a new secret (decision E2).

### Single use

A TOTP may open the view as often as anybody likes; reading is harmless.
**"Pay"**, however, uses up the combination `(payId, evseId, totp)`. A
second phone with the same photograph gets no further than the view. Used
codes are remembered only for as long as the window lasts (3 × validity).

### TOTP out of the address bar and the log

After a successful check the server creates a **payment session** (an ID
with 128 bits of randomness). The page replaces the URL with
`/s/{sessionId}` through `history.replaceState`. Reloading then still
works, and a screenshot of the address bar gives away no code. The access
logs blank out the `totp` parameter.

## 5. The payment session

### States

```
 Checked ──Pay──▶ PaymentRunning ──PSP ok──▶ StartRequested ──TransactionEvent Started──▶ Charging
    │                   │                         │                                         │
    │                   ├─PSP declined/timeout────┤                                    Stop / limit
    │                   ▼                         ▼                                         ▼
    └──expiry──▶ Dropped   Failed ◀──station refuses                                   Ended ──▶ Settled
```

| Transition | OCPP 2.1 to the station | Payment |
|---|---|---|
| Pay | `NotifyWebPaymentStarted(evseId, timeout)`: the station shows "payment in progress" and does not let a card have the EVSE | pre-authorization (the maximum amount is held) |
| PSP declined / timeout | `NotifyWebPaymentFailed(evseId, errorMessage)` (vendor extension, present in WWCP_OCPP) | the hold lapses |
| PSP ok | `RequestStartTransaction(evseId, idToken, remoteStartId, TransactionLimits{MaxCost})` | – |
| Station refuses / does not answer | – | cancel the hold |
| Started | matched through `remoteStartId` → `transactionId` | – |
| Stop button | `RequestStopTransaction(transactionId)` | – |
| Ended | from `TransactionEvent` (meter values, signed where available) | capture the actual amount, release the rest |

- **`MaxCost` = the amount held.** The station stops by itself before the
  hold is exceeded. That is the safeguard for when the connection to the
  CSMS breaks.
- **`idToken`.** Made per payment session, valid only for this EVSE and
  this session. Its type is decision E5: OCPP 2.1 has a type of its own for
  direct payment, which WWCP_OCPP's `IdTokenType` does not have yet. Until
  then, `Central`.
- **Persistence.** Payment sessions are written whole, through a temporary
  file, as `StationsAtLocations` is. A restart of the CSMS during a charge
  must lose neither the settlement nor the stop button.

### Who may stop?

There is no sign-in. The right to stop is holding the session:

- a cookie `HttpOnly; Secure; SameSite=Strict`, valid only on the web
  payment origin, carrying a second random value (not the session ID);
- and a **return link** with the same value. The page offers to save it,
  and to send it by e-mail with the receipt if wanted. It works from
  another device or after cookies were deleted.

Stopping is a `POST` with that value. Without it, one can only look at the
state, and only with the session ID.

## 6. HTTP interface of the web payment server

| Method and path | Purpose |
|---|---|
| `GET /p/{payId}/{evseId}?totp=…` | serves `pay.html`, always the SPA; the check is the next call |
| `POST /api/check` `{payId, evseId, totp}` | steps 1–4 of section 4 → `{ok:false, reason}` or `{ok:true, sessionId, station, evse, tariff}` |
| `GET /api/sessions/{id}` | state, tariff, energy and cost so far (polling or SSE) |
| `POST /api/sessions/{id}/pay` | pay: uses up the TOTP, `NotifyWebPaymentStarted`, returns the redirect to the PSP |
| `POST /api/psp/{provider}/webhook` | the PSP's result, signed and checked per provider |
| `POST /api/sessions/{id}/stop` | stop, with proof of holding the session |
| `GET /api/sessions/{id}/receipt` | the receipt after settlement |
| `GET /api/sessions/{id}/receipt/ocmf` | the document the meter signed, as a file (`404` where there is none) |
| `GET /api/sessions/{id}/receipt/chargy` | the transparency record of Chargy, as a file (`404` where there is none) |
| `GET /s/{id}` | the SPA for an existing session |

JSON is sent with `Cache-Control: no-store`. The size of every request is
limited (as `MaxRequestSize` is in the kiosk). The reasons in `reason` are a
fixed list: `expired`, `invalid`, `occupied`, `outOfOrder`, `offline`,
`reserved`, `busy`. `invalid` also covers "unknown station".

On failure the status code is `200` with `ok:false`, except for `429`. The
page is for people. A `403` does not help the phone, but it helps anybody
trying to sweep the space of IDs.

## 7. Tariff

- **Source.** The OCPI tariffs the CSMS already holds as a CPO. The way
  there is `StationsAtLocations`: station → location → EVSE → connector →
  `tariff_ids`. Of those, the tariff of type `AD_HOC_PAYMENT` applies. If
  there is none, there is no charging view either. The page then says
  "does not work – no price set". No price, no sale.
- **"Current".** For tariffs with time-of-day or weekday restrictions, the
  server works out the element that applies now, in the location's time
  zone. The page shows the current element and the next change ("from
  22:00, €0.39/kWh").
- **Frozen.** On payment, the tariff ID, `last_updated` and a hash of the
  tariff are recorded in the payment session. Settlement uses that state.
  A later change to the tariff does not touch the running charge.
- **Presentation.** Gross prices, in the order kWh, minute, session, rest.
  The amount held is stated before paying. What AFIR Art. 5 and the German
  Price Indication Ordinance (PAngV) ask of it is in section 12.
- **Station.** For OCPP 2.1 stations the same tariff can also go to the
  display through `SetDefaultTariff`. Screen and phone then agree. This is
  optional, see phase 4.

## 8. Payment provider

- **Interface `IWebPaymentProvider`**: `Hold(session, amount, currency)`
  → payment id and redirect, `Capture(payment, amount)`, `Cancel(payment)`,
  `TryVerifyWebhook(header, body, now)` → the event, or why not.
- **Card data never touches the CSMS.** It goes through the PSP's hosted
  page or redirect. That keeps the CSP strict and the PCI scope minimal.
- **First provider: `FakePSP`** for the test bench and the tests. It runs
  in the process, with a page "accept payment / decline / do not answer".
  Real providers (Stripe, Adyen, Mollie …) come only in phase 3; which one
  is decision E6.
- **The PSP's credentials** are in the CSMS's configuration file, are never
  read over HTTP and go through the existing store seams
  (`BeforeWriting`). This matches how the station treats `sharedSecret`.

## 9. Open decisions

| # | Question | Proposal |
|---|---|---|
| E1 | How does the CSMS know each station's secret? (a) It is in both files. (b) The CSMS makes it and sets it through `SetVariables` on `WebPaymentsCtrlr.SharedSecret` (OCPP 2.1 only, security profile ≥ 2 only). (c) It is derived per station from a master key of the CSMS and copied into the station's file. | (b) for 2.1, (a) for 1.6 and the test bench. Note: (b) contradicts the station's present rule "only from the file". That rule is about HTTP; OCPP over an authenticated connection would be a deliberate exception. |
| E2 | Bind the TOTP to the EVSE (HMAC derivation) | yes, on station and CSMS at the same time |
| E3 | `{payId}` as a placeholder of the station, or written literally into the template | a placeholder; the value comes from the station's file or through `SetVariables` |
| E4 | Port 2353 as the default | yes |
| E5 | `IdTokenType` for web payments | check against the OCPP 2.1 edition, add the missing type to WWCP_OCPP |
| E6 | First real PSP | phase 3 without one: settlement, capture, receipt and signed webhooks against FakePSP; the provider follows |
| E7 | Receipt by e-mail (needs SMTP) or only as a page/PDF | a page first |
| E8 | OCPP 1.6 stations | phase 4: `RemoteStartTransaction` and the vendor extensions `NotifyWebPayment*` |

## 10. Phases

**Phase 1 – server, check, view (no money).** `WebPaymentHTTPAPI` on a
port of its own, with a configuration section `webPayments` (`enabled`,
`address`, `port`, `publicBaseURL`, stations → `payId` and secret). Plus
`POST /api/check`, the "does not work" page, the charging view with the
tariff but without buttons, and the shared TOTP check.
*Acceptance:* a valid code of the real ChargingStation opens the view. An
expired code, a tampered one and one for an unknown `payId` all get the
same `invalid` answer. A port scan shows that 2353 answers no
administration route. The CSP headers are set.

**Phase 2 – start/stop with FakePSP.** The payment session with
persistence, `NotifyWebPaymentStarted/Failed`, `RequestStartTransaction`
with `TransactionLimits`, `RequestStopTransaction` and proof of holding the
session. **On the ChargingStation:** the OCPP requests must start an
`AdHoc` session in the kiosk or show "payment in progress". There must be no
second, parallel notion of a session in `TestChargingStationNode`.
*Acceptance:* an interop test in `InteropTests`, from the station's QR code
through `check`, `pay` (FakePSP ok), charging and stop to the receipt. Plus
the same flows with a declined payment, a timeout, a disconnected station
and a restart of the CSMS during the charge.

**Phase 3 – settlement, capture, receipt (without a real PSP yet).**
Done:

- *Settlement* (`WebPaymentSettlement`) from the OCPI tariff frozen at
  "pay" and the meter readings of the TransactionEvents. The charge is cut
  wherever a restriction may change (local time of day and day, energy,
  duration, each reading); each piece is priced by the first element that
  holds, ENERGY for what flowed, TIME while charging, PARKING_TIME while the
  car stood (`chargingState`), FLAT once at the start. Step sizes round the
  whole of a dimension up. Power restrictions use the mean power between
  two readings; elements for a current or a reservation are never applied.
  Money is rounded to the cent line by line; min/max price are a line of
  their own. (No interpolation since phase 4: see *Signed readings at a
  change of the price* there.)
- *Limit.* Once the settlement reaches the amount held, the CSMS sends
  `RequestStopTransaction` once; at most the amount held is taken.
- *Capture* after `Ended`, or a release where nothing is owed. A provider
  that cannot is tried again by the sweep with backoff (10 tries, at most
  an hour apart), across restarts; then "failed" and an error in the log.
- *Webhooks* at `POST /api/webhooks/{provider}`, believed only with a valid
  HMAC-SHA256 signature (`t=…,v1=…`), at most 5 minutes old, each event id
  once. A hold of another amount or currency starts nothing. FakePSP's
  decision now goes through the same check.
- *Receipt* with number, issuer (`webPayments.issuer`), lines, net, VAT by
  rate, total, held/taken/released.

Still open: the adapter of a real provider (E6), and the points of
section 12.

**Phase 4 – rounding off.** OCPP 1.6 stations, languages (de/en first),
`SetDefaultTariff` to the display, and a link to the transparency record
(Chargy LiveLink from ChargyCore) on the receipt.

Done so far:

- *OCPP 1.6.* The same session, started with `RemoteStartTransaction`
  and a token of 20 characters (`WP` and 18 hex digits, as long as an
  idTag may be), at the connector that is the EVSE. The station's
  `StartTransaction` with that token names the transaction (the CSMS
  gives its id); `MeterValues` carry the readings (Wh or kWh, plain
  values only), `StatusNotification` whether the car takes energy
  (`Charging`; not: `SuspendedEV`, `SuspendedEVSE`, `Finishing`), and
  `StopTransaction` the end. Stopped with `RemoteStopTransaction` - on
  the phone, or by the CSMS once the amount held is spent, as OCPP 1.6
  has no limit of cost. `NotifyWebPaymentStarted`/`Failed` are
  DataTransfers of the vendor `cloud.charging.open`, `{connectorId,
  timeout}` and `{connectorId, errorMessage}`. The station answers them
  and the remote start/stop over OCPP 1.6 as over OCPP 2.1.
- *Section 12, points 1-3:* time prices per minute, no sale without a
  price per kWh, the hold at most 250 € where `issuer` is set.
- *SetDefaultTariff (CSMS).* Each EVSE of an OCPP 2.1 station of the
  page is given its ad hoc tariff, net with the VAT as a tax rate, once
  it reports its status after a registration and again when the tariff
  of OCPI changes; the tariff id is `{id}@{last_updated}`. A refusal is
  only logged: the page shows the price all the same.
- *SetDefaultTariff (station).* The station keeps the tariff of each
  EVSE (EVSE 0: of all of them) and refuses one for an EVSE it does not
  have, or another tariff under an id it keeps (`DuplicateTariffId`).
  The kiosk display shows the price gross - the net price times one and
  its tax rates -, per kWh first, then per minute of charging, per
  minute standing after it and once a charge, with the VAT in it. Of
  the prices of a dimension it shows the first whose conditions hold
  now, in the station's local time, for a charge that starts now; a
  price that may change during the charge is marked, and the least and
  the most a charge costs (`MinCost`, `MaxCost`) are said beneath. A
  `ClearTariffs` takes the tariffs it names away - all of them where it
  names none, those of one EVSE where it names that EVSE - and the
  display no longer shows their price; `GetTariffs` says which tariffs
  the station keeps, and at which EVSEs each is in force. The station
  counts no costs: the CSMS does.
- *Signed readings at a change of the price.* Energy is never
  interpolated between two readings: what flowed is known at the readings
  the meter signed (the OCMF document of the charge, where it verified),
  and at the start and the end; readings that were not signed say whether
  the car charged, not how much. Where the price stays the same between
  two such readings, or changes only with the energy so far (the first
  10 kWh), the energy is billed as it is. Where it changes with the clock
  or the duration, the meter must have signed a reading at the change
  (OCMF `TX` "T", within 2 s of it). Where it did not, the energy in
  between is billed at the lowest price that held in it, the settlement
  lists it under `billingErrors`, the CSMS logs a billing error, and the
  receipt says that the lower price was billed. Time is measured by the
  clock and needs no reading. The meter reading "T" at the change itself
  is still open: the session model of the Modbus/TLS meter has only start
  and stop.
- *What the meter signed, on the receipt.* The CSMS keeps the OCMF
  document the station sends with the end of the transaction - in the
  `signedMeterValue` of the `Ended` TransactionEvent (OCPP 2.1, with
  the meter's public key), or as a `SignedData` value in the
  `transactionData` of `StopTransaction` (OCPP 1.6, without a key). It
  checks it with ChargyCore, and the receipt says what it found:
  signed and valid, not valid, signed but without the key (it is on
  the meter), or nothing signed at all. Two files go with it, on the
  same terms as the receipt: the OCMF document, which most
  transparency software reads, and the transparency record of Chargy,
  which carries the same document and what OCMF has no place for -
  the operator, the location with its address, the station and EVSE,
  the tariff and what each part of the charge cost. Instead of a link
  to a Chargy LiveLink service, the files are offered to be saved and
  checked offline.

## 11. Deliberately left out

- Accounts, contracts, stored payment methods. Whoever comes back is a
  customer of an EMSP, not of this page.
- OCPI: the CPO's ad hoc sessions do not go through a roaming partner. Here
  OCPI only supplies the tariff.
- Paying while the station is offline. Without a connection the CSMS can
  send neither `NotifyWebPaymentStarted` nor `RequestStartTransaction`. The
  page then says "does not work – station not reachable" before anybody
  pays.

## 12. Legal check (phase 3)

*Not legal advice.* What follows compares the page with the texts as read on
6 December 2026. It is meant to show where to look, not to replace a lawyer.
Only PAngV § 14 and UStDV § 33 were read word for word. The AFIR article was
read partly in full and partly through a summary, so its wording must be
checked before relying on it. The LSV could not be loaded and is **not
checked**.

| Rule | What it asks | Where the page stands |
|---|---|---|
| AFIR Art. 5(1) – payment methods | For recharging points deployed from 13 April 2024: a card reader, a contactless device, or – **below 50 kW only** – a secure internet payment such as a QR code. From **1 January 2027**, points of 50 kW or more on the TEN-T network and on safe and secure parking areas need a card reader or a contactless device, older ones included. | The web payment page is enough on its own only below 50 kW. At 50 kW or more it can be offered besides a terminal, not instead of one. The CSMS does not check this; whoever configures `webPayments.stations` must. |
| AFIR Art. 5(3) – the price | Reasonable, easily and clearly comparable, transparent and non-discriminatory. | The page shows the whole tariff, every element, before paying. |
| AFIR Art. 5(4), recital 33 – shown before the charge | At 50 kW or more, the price is based on the price per kWh, and a fee per minute against long occupancy may be added. Below 50 kW, all components are shown, in this order: per kWh, per minute, per session, the rest. If the price is on a webpage, it must be on the page that is paid on, and shown before the charge starts. | The order is kWh, time, session, parking (`AdHocTariff`) ✓. The price is on the same page, before "pay" ✓. Time is shown per minute ✓ (phase 4). A tariff without an ENERGY price is not sold ✓ (phase 4). |
| AFIR – after the charge | No rule about receipts found. | – |
| PAngV § 14(2) | The price per kWh (Arbeitspreis) is shown at the charging point. Where a web-based system is used, the system shows it, at the latest before charging starts. | ✓ The view shows it before "pay". A tariff without an ENERGY price, which has no Arbeitspreis, is not sold ✓ (phase 4). |
| PAngV § 14(3), (4) | Any other price is shown in full next to the Arbeitspreis. The unit is 1 kWh. | ✓ All prices are on one card. The unit is kWh. |
| UStDV § 33 – invoice of up to 250 € | The issuer's full name and address, the date, the quantity and kind of the service, and the gross amount with the tax rate. | ✓ With `webPayments.issuer` configured: issuer, date, lines with quantities, total and VAT by rate. Without it, the receipt says it is not an invoice. Above 250 € gross a full invoice is needed (§ 14 UStG), which an anonymous page cannot write: with `issuer` set, `holdAmount` may be at most 250 € ✓ (phase 4). |
| Calibration law (MessEG/MessEV, not read here) | Billing on calibrated meter values that the customer can check. | The total energy is the difference between the readings the meter signed. Energy is never interpolated between readings (decided on 10 December 2026): where the price changes during a charge, the meter must sign a reading at the change; where it did not, the energy in between is billed at the lower price and the settlement says so as a billing error (phase 4). |
| LSV § 4 | Not loaded (gesetze-im-internet.de answered 404). | **Not checked.** |

Follow-up from this check, for phase 4 or earlier:

1. ~~Show time prices per minute (AFIR Art. 5(4)).~~ Done in phase 4.
2. ~~A warning (or a refusal) for an ad hoc tariff without an ENERGY
   price.~~ Done in phase 4: a warning in the log, and the page sells
   nothing ("noPrice").
3. ~~Cap `holdAmount` at 250 € where `issuer` is set, or explain why
   not.~~ Done in phase 4: a configuration with more is refused.
4. ~~Check the calibration-law question about interpolated tariff
   periods.~~ Decided in phase 4: no interpolation; a signed reading at
   every change of the price, or the lower price and a billing error.
5. Read LSV § 4 in force and the full AFIR Art. 5 text.
