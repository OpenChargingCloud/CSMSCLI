# A signed reading at a change of the price

Drafted on 10 December 2026, with the review of the meter's session.

**Built** (11 December 2026): the meter (ModbusTLSEnergyMeter 7cebd80;
`at` at point 11150, the model 11162 long), the constants in WWCP_Node,
the station (`ChargingStation.TariffChanges.cs`) and its test meter, the
station's `ChangeTransactionTariff`, and the CSMS's: it sends it for a
charge on the payment page, by hand or by itself where the tariff became
cheaper, and settles each tariff from the reading at its change. The
test across a change through station, meter and CSMS followed on 12
December.

**Built** (13 December 2026): the `TT` period text, gross in cents in
the Bonn profiles (`001` energy, `002` energy and idle, `003` time), one
period for each tariff, oldest first; a `ChangeTransactionTariff` of its
own in OCPP 1.6 (WWCP_OCPP), answered by the station and sent by the
CSMS; tariff changes of charges started with a charging ticket, each
tariff a charging period of its OCPI CDR.

**Built** (13 December 2026, later): over OCPP 1.6 the meter's public key
and the default tariff, so a charge across a change is checked and
signed with its texts as over OCPP 2.1 - see [OCPP 1.6](#ocpp-16).

**Built** (14 December 2026): a document that came without the meter's
key is not billed short any more - the CSMS asks the station for the key
before it settles: `MeterPublicKey<n>` over OCPP 1.6, `FiscalMetering`'s
`PublicKey` at the EVSE over OCPP 2.1. The station has the setting
`PublicKeyWithSignedMeterValue` over OCPP 2.1 too (`OCPPCommCtrlr`), and
on its Meters page.

## Why

Since CSMS f18968d the CSMS never interpolates energy between two readings
(decided on 10 December 2026). Where the price of energy changes during a
charge with the clock or with the duration, the meter must have signed a
reading at the change. Where it did not, the energy in between is billed at
the lower price, and the settlement, the log and the receipt say so.

Today no meter of ours can sign such a reading. The Modbus/TLS meter signs a
session as one OCMF document with two readings, `B` at the start and `E` at
the end. So every charge across a change of the price is billed at the lower
price, with a billing error.

OCMF has a place for the missing reading: `TX` `"T"`, a reading taken at a
change of the tariff, inside the document of the session. It is not the
pagination `"T<n>"` the meter already writes; that only counts documents.

## The meter (ModbusTLSEnergyMeter)

**One command more.** Model 64900 moves no point; new points are appended
after the document (SunSpec readers go by the model's length, so the end
of the list moves, nothing else):

| Point | | |
|---:|---|---|
| 0 | command | `1` starts a session, `2` stops it, **`3` a reading at a change of the tariff** |
| 68 | session id | for `3` as for `2`: the session meant, when the station wants to be sure |
| 196 | `TT` | for `3`: the tariff of the period that begins - optional |
| new | at | **commanded** - for `3`: when, UTC seconds (32 bit); `0` is now |
| new | last `T` time, last `T` kWh | the reading last taken, to read back |

- **Now, or at a given time.** With `at` = 0 the meter reads the counter at
  once. With a time it takes the reading itself at that moment, so the cut
  does not hang on the station's timing. The station can command the next
  change as soon as it knows it.
- The reading (time, kWh, the time-sync letter) is kept with the running
  session in `<data>/sessions/session.json`, so a restart loses none.
  Nothing is signed or handed out yet: at the stop the session's one
  document is `B`, then every `T` in order, then `E`, signed with the key
  the session began with. (`TX` `"T"`; not the pagination `"T<n>"`.)
- **Tariff periods.** Where the station wrote a tariff text before the `3`,
  the meter appends it to `TT` as the period that begins; `TT` is then the
  periods in order, separated by `|` (`001;EUR;0;35;0;0|001;EUR;0;25;0;0`),
  as ChargyCore reads it. Without one the period keeps its tariff, and the
  `T` reading is only a cut. What a connection wrote is that connection's,
  as for a start.
- **Read back.** The last `T` reading's time and kWh stand in the appended
  registers, so the station's `TariffChanged` meter value is the very one
  that will be signed.
- Refusals: no session running → exception `03`, as for a stop; another
  session's id → `03` (`NotThisSession`); counter unreadable → `04`; a `T`
  below the last reading → refused like a stop below the start; a document
  that would no longer fit → `03` (`TooManyReadings`). Whether it fits is
  counted in bytes - `B`, the `T`s so far, `E` and `TT` with the signature
  of the session key's algorithm (ML-DSA-87 alone is ~9254 hex characters)
  in 8192 registers - with a cap on the count besides.
- A meter that does not know `3` answers `03` ("3 is no command"). A station
  logs that and goes on; the CSMS then bills the lower price. So old meters
  and new stations get along, and the other way round.
- The JSON API gets the same: `POST /api/v1/sessions/tariff-change`, with
  an optional `{"stationSessionId": "...", "at": "...", "tariffText": "..."}`,
  answers the time and the value taken.
- Who may: the same as for start and stop (`GridServiceSunSpec`).

## The node library (WWCP_Node)

`MeterSessionModel.TariffChange = 3`, the appended points (`At`, the last
`T` reading) and the new length, and the README's table. The station's
`EVSEMeter.Command` already writes a command with parameters.

## The charging station

- **When.** The station knows the tariff in force for a transaction: the
  default tariff of the EVSE (`SetDefaultTariff`), or one the CSMS gave the
  transaction (`AuthorizeResponse`, `ChangeTransactionTariff`). From the
  energy prices of that tariff and their conditions (`startTimeOfDay`,
  `endTimeOfDay`, `dayOfWeek`, `validFromDate`, `validToDate`, `minTime`,
  `maxTime`), in the station's local time, it works out the next moment the
  price of energy changes. A change that depends on the energy so far
  (`minEnergy`, `maxEnergy`) needs no reading: the CSMS cuts the energy
  itself.
- **Ahead of it** it commands `3` with `at` = that moment and the tariff
  text of the period that begins. After the moment it reads the `T`
  reading back and sends a `TransactionEvent` `Updated` with the trigger
  reason `TariffChanged` and that reading as its meter value; then it
  commands the next change. A meter that cannot take a time gets `3` at
  the moment itself; the CSMS accepts a reading up to 2 s after the change.
- **A new tariff for a running transaction** (`ChangeTransactionTariff`)
  is a change too: a `3` at once, then `TariffChanged` with the new
  tariff's id as the transaction's `tariffId`; the next change is looked
  for in the new tariff, and replaces what the meter was told for the one
  before. Refused: `TxNotFound`, and `NoCurrencyChange` for a tariff in
  another currency. (Built in the station and in the CSMS.)
- **Refused or failed:** a warning in the log, and the `TariffChanged`
  event all the same. The station does not try to bill; the CSMS does.
- **Test meter.** The station's `SigningMeter` (tests) learns `3` and writes
  the `T` readings into its document.

## The CSMS

Done (f18968d): the `T` readings of a verified OCMF document are where it
cuts the energy. One test more once a station can do it: a day/night tariff
across 22:00 through the real station, settled without a billing error.

Done (`CSMS.TransactionTariffs.cs`): another tariff for a charge on the
payment page while it runs, with `ChangeTransactionTariff`.

- **When.** By hand,
  `POST /api/v1/transactions/{station}/{transactionId}/tariff` with a
  tariff of OCPI. By itself where a changed tariff of OCPI is cheaper for
  the EVSE: the same tariff at lower prices. A dearer one waits for the
  next charge (decided 11 December 2026).
- **From when.** From the `TariffChanged` event with the new tariff's id,
  and from that moment snapped to the signed `T` reading within 2 s. Without
  such a reading, the lower price and a billing error, as at any change.
- **Settled.** Tariff by tariff, each line saying which one priced it. The
  flat price is charged once, by the first tariff. A least price applies
  only where every tariff has one, the lowest; of the most prices, the
  lowest. Only the same currency, and the same taxes included.
- **Refused or not answered:** the charge keeps its tariff; the log says why.

## OCPP 1.6

OCPP 1.6 has `ChangeTransactionTariff` here as a message of its own, not
a `DataTransfer`: the tariff of OCPP 2.1, the transaction by its id of
OCPP 1.6, the status info as OCPP 1.6 has it. The station takes it as
over OCPP 2.1 and has its meter read at once. With no `TransactionEvent`
`TariffChanged`, the change holds from when the station said yes.

- **The tariff at the start.** OCPP 1.6 has no `SetDefaultTariff`; it
  has that of OCPP 2.1 here as a message of its own, the EVSE by its
  connector id (0 for all), the status info as OCPP 1.6 has it. The CSMS
  gives it as over OCPP 2.1, so the session begins with its `TT` text,
  and the station knows when the price of that tariff changes.
- **The meter's key.** As the OCA paper "Signed Meter Values in OCPP"
  (v1.0, 2025-02-10) has it for OCPP 1.6: the value of the format
  `SignedData` is the `SignedMeterValueType` of OCPP 2.x as JSON - the
  document in base64, the key as `oca:base16:asn1:<hex>` in base64 -,
  sent unless the configuration key `PublicKeyWithSignedMeterValue` is
  `Never`; the read-only `MeterPublicKey1`, `2`, ... say the key of each
  EVSE's meter. The CSMS checks the `T` reading with that key. For a
  document that came without it - `Never`, or a plain document - the
  CSMS asks for `MeterPublicKey<n>` before it settles the charge; only
  a station that does not answer within 30 seconds, or has no key, is
  billed at the lower price, with a billing error. Over OCPP 2.1 the
  same is `OCPPCommCtrlr`'s `PublicKeyWithSignedMeterValue` and
  `FiscalMetering`'s `PublicKey` at the EVSE, after the same paper.

## Order

1. The meter: command `3` now and at a time, the `T` readings, the `TT`
   periods, the read-back, the JSON API, its tests and README (the meter's
   session offers to build it).
2. WWCP_Node: the constants and the new length.
3. The station: the moments, the command, `TariffChanged`, the test meter.
4. The CSMS and Interop: the test across 22:00.

ChargyCore.NET knows `TX` `"T"` and reads `TT` as periods separated by `|`;
it keeps a document with several periods one session.
