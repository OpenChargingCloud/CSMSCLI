/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of CSMSCLI <https://github.com/OpenChargingCloud/CSMSCLI>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using cloud.charging.open.protocols.WWCP.POI;

using cloud.charging.open.ChargingStation.Tests;

using EVSE_Id = cloud.charging.open.protocols.WWCP.POI.EVSE_Id;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// EV Taler charging from end to end, without the page and the payments:
    /// the real CSMS as the charging control of EV Taler starts a charge on
    /// the real station over OCPP 2.1, held to the credit paid, raises it, and
    /// tells the backend of EV Taler the start with the reading the meter
    /// signed when it began, what was delivered, and the end with the
    /// session's document (concepts/EVTaler.md of WWCP_POI, 5.4 and 9).
    /// </summary>
    public partial class InteropWebPaymentTests
    {

        #region (private) EVTalerEvents

        /// <summary>
        /// What the CSMS tells the backend of EV Taler, as it was told.
        /// </summary>
        private sealed class EVTalerEvents : IEVTalerChargingEvents
        {

            public ConcurrentQueue<EVTalerSignedMeterValue?>  Started    { get; } = new();
            public ConcurrentQueue<Decimal>                   Delivered  { get; } = new();
            public ConcurrentQueue<(EVTalerSignedMeterValue? EndValue, String Reason)>  Ended  { get; } = new();

            Task IEVTalerChargingEvents.Started(String SessionId, EVTalerSignedMeterValue? StartValue)
            {
                Started.Enqueue(StartValue);
                return Task.CompletedTask;
            }

            Task IEVTalerChargingEvents.Delivered(String SessionId, Decimal Quantity)
            {
                Delivered.Enqueue(Quantity);
                return Task.CompletedTask;
            }

            Task IEVTalerChargingEvents.Ended(String SessionId, EVTalerSignedMeterValue? EndValue, String Reason)
            {
                Ended.Enqueue((EndValue, Reason));
                return Task.CompletedTask;
            }

        }

        private static String DocumentOf(EVTalerSignedMeterValue Value)
            => Encoding.UTF8.GetString(Convert.FromBase64String(Value.SignedMeterData));

        #endregion


        #region AnEVTalerCharge_IsHeldToItsCredit_Raised_AndEndsAtIt()

        /// <summary>
        /// The CSMS starts a charge for a session of EV Taler, held to the
        /// credit of its first step: the station tells the reading its meter
        /// signed when the charge began, and the backend is given it. The
        /// credit is raised while it charges, the station holds the charge to
        /// the new one at once - asked for a TransactionEvent, whose answer
        /// raises it - and ends it there: the end with the session's one
        /// document, the reason "limit".
        /// </summary>
        [Test]
        public async Task AnEVTalerCharge_IsHeldToItsCredit_Raised_AndEndsAtIt()
        {

            var pki = TestStations.TemporaryDirectory("interop-evtaler-pki");

            try
            {

                await new org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI.ModbusPKI().BuildPKI(pki, "EnergyMeter01");

                // A meter that signs the reading a session begins at on its own.
                var signer = new SigningMeter { Counter = 0m, SignsTheBegin = true };

                await using var meter = await MeterOnTheBench.Serving(pki, signer);

                await AStationThatDials("OCPP2.1");
                await TheMeterOfEVSE1Signs(pki, meter);

                var evse     = EVSE_Id.Parse(EVSEAtTheLocation(csms!)!.Value<String>("evse_id")!);
                IEVTalerChargingControl control = csms!;

                // The code on the display is the one the page takes.
                var qrCode   = new Uri(OnTheDisplay["qrCode"]!.Value<String>("url")!);
                var totp     = Uri.UnescapeDataString(qrCode.Query.TrimStart('?').Split('&').
                                                         Select(pair => pair.Split('=', 2)).
                                                         Single(pair => pair[0] == "totp")[1]);

                var payments = await control.WebPaymentsOf(evse, CancellationToken.None);

                Assert.Multiple(() => {
                    Assert.That(payments,                                                  Is.Not.Null, $"the EVSE '{evse}' is none of the page");
                    Assert.That(payments!.IsCurrent(totp, DateTimeOffset.UtcNow),          Is.True,     "the code on the display is not current");
                    Assert.That(payments!.IsCurrent("000000000000", DateTimeOffset.UtcNow), Is.False);
                });

                Assert.That(await control.WhyNotStart(evse, CancellationToken.None), Is.Null);

                // The first step: 6 seconds.
                var events   = new EVTalerEvents();
                var clock    = Stopwatch.StartNew();
                var why      = await control.Start(evse, "evtaler-session-1", new EVTalerChargingLimit(0.1m, EVTalerCovers.Minutes), events, CancellationToken.None);

                Assert.That(why, Is.Null, $"{why}{Log}");

                // Started, and given the reading the meter signed at the start.
                await Until(() => events.Started.Any(value => value is not null), "The backend given the signed start");

                var start = events.Started.First(value => value is not null)!;

                Assert.Multiple(() => {
                    Assert.That(start.EncodingMethod,  Is.EqualTo("OCMF"));
                    Assert.That(DocumentOf(start),     Does.Contain("\"TX\":\"B\"").And.Not.Contain("\"TX\":\"E\""), DocumentOf(start));
                });

                Assert.That(await control.WhyNotStart(evse, CancellationToken.None), Is.Not.Null, "a second charge would start at the EVSE");

                // The second step: up to 15 seconds.
                await control.RaiseLimit("evtaler-session-1", new EVTalerChargingLimit(0.25m, EVTalerCovers.Minutes), CancellationToken.None);

                await Until(() => stationSaid.Any(message => message.Contains("holds the charge to") && message.Contains("from now on")),
                            "The station holding the charge to the raised credit");

                await Until(() => !events.Ended.IsEmpty, "The charge ending at its credit", Seconds: 40);

                var (endValue, reason) = events.Ended.Single();

                Assert.Multiple(() => {

                    Assert.That(reason,                         Is.EqualTo(EVTalerStopReasons.Limit), Log);
                    Assert.That(clock.Elapsed,                  Is.GreaterThan(TimeSpan.FromSeconds(10)), "it ended at the credit of the first step");
                    Assert.That(endValue,                       Is.Not.Null, Log);
                    Assert.That(DocumentOf(endValue!),          Does.Contain("\"TX\":\"B\"").And.Contain("\"TX\":\"E\""));
                    Assert.That(events.Started.Count(value => value is not null), Is.EqualTo(1), "the signed start was told more than once");
                    Assert.That(events.Delivered,               Is.Not.Empty);
                    Assert.That(events.Delivered.Max(),         Is.GreaterThan(0.1m).And.LessThanOrEqualTo(0.5m), "minutes delivered");

                });

                await Until(() => control.WhyNotStart(evse, CancellationToken.None).Result is null, "The EVSE taking the next charge");

                TestContext.Out.WriteLine(Log);

            }
            finally
            {
                TestStations.ForgetIssuingCAs(AuthoritiesOf(pki));
                TestStations.Remove(pki);
            }

        }

        #endregion


        #region APhone_PaysInStepsWithGNUTaler_OnThePage_AndStops()

        /// <summary>
        /// EV Taler on the payment page, from end to end: the phone opens the
        /// page with the code on the display - also as JSON, as an app reads
        /// it -, asks what can be paid for in steps, and asks for a session.
        /// The CSMS proves the station in the roaming network of its trust
        /// anchor, asks its own backend of EV Taler sessions in process, and
        /// shows the first offer once it passed the checks. The step is paid at
        /// the merchant, the station charges, the reading its meter signed at
        /// the start is among the events, the phone stops it with its key, and
        /// the settlement refunds what was paid and not delivered.
        /// </summary>
        [Test]
        public async Task APhone_PaysInStepsWithGNUTaler_OnThePage_AndStops()
        {

            var pki = TestStations.TemporaryDirectory("interop-evtaler-page-pki");

            try
            {

                await new org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI.ModbusPKI().BuildPKI(pki, "EnergyMeter01");

                // 0.4 kWh a session, signed at its start and at its end.
                var signer = new SigningMeter { Counter = 0m, PerSession = 0.4m, SignsTheBegin = true };

                await using var meter = await MeterOnTheBench.Serving(pki, signer);

                #region The roaming network proving the station, and the merchant

                var operatorId  = ChargingStationOperator_Id.Parse($"{csms!.PartyId.CountryCode}*{csms.PartyId.PartyId}");

                await using var hub = await EVTalerHub.Start(operatorId,
                                                             ChargingStation_Id.Parse($"{operatorId}*S{StationName}"),
                                                             EVSE_Id.Parse($"{operatorId}*E{StationName}*1"),
                                                             "SNSIGN",
                                                             Convert.FromHexString(SigningMeter.PublicKey),
                                                             0.60m);

                var keyFile = Path.Combine(directory, "evtaler-settlement.key.pem");
                hub.WriteSettlementKey(keyFile);

                configuration["webPayments"]!["evTaler"] = new Newtonsoft.Json.Linq.JObject(
                                                               new Newtonsoft.Json.Linq.JProperty("trustAnchor",          hub.TrustAnchor),
                                                               new Newtonsoft.Json.Linq.JProperty("operatorId",           operatorId.ToString()),
                                                               new Newtonsoft.Json.Linq.JProperty("merchantURL",          EVTalerHub.MerchantURL),
                                                               new Newtonsoft.Json.Linq.JProperty("merchantAccessToken",  EVTalerHub.AccessToken),
                                                               new Newtonsoft.Json.Linq.JProperty("settlementKeyFile",    keyFile)
                                                           );

                await csms.DisposeAsync();
                csms = null;
                csms = await InteropHelpers.StartedAgain(() => StartedCSMS(Again: true));

                csms.EVTalerMerchantHandler = hub.Merchant;

                Assert.That(csms.EVTalerOffered, Is.True, Log);

                #endregion

                await AStationThatDials("OCPP2.1");
                await TheMeterOfEVSE1Signs(pki, meter);

                using var phone = Phone();

                #region The address of the code, as an app reads it

                var scanned = new Uri(OnTheDisplay["qrCode"]!.Value<String>("url")!);

                using (var asJSON = new HttpRequestMessage(HttpMethod.Get, scanned.PathAndQuery))
                {

                    asJSON.Headers.Accept.ParseAdd("application/json");

                    using var answer  = await phone.SendAsync(asJSON);
                    var json          = Parse(await answer.Content.ReadAsStringAsync());

                    Assert.Multiple(() => {
                        Assert.That(answer.Content.Headers.ContentType?.MediaType,  Is.EqualTo("application/json"));
                        Assert.That(json.Value<Boolean>("ok"),                      Is.True, json.ToString());
                        Assert.That(json.Value<Boolean>("evTaler"),                 Is.True, json.ToString());
                        Assert.That(json["links"]?.Value<String>("evTaler"),        Does.StartWith("/api/sessions/").And.EndWith("/evtaler"));
                    });

                }

                Assert.That(await phone.GetStringAsync(scanned.PathAndQuery), Does.Contain("id=\"pay\""), "a browser gets the page");

                #endregion

                var session = await ScannedAndChecked(phone);

                #region What can be asked for

                var options = await Get(phone, $"api/sessions/{session}/evtaler");

                Assert.Multiple(() => {
                    Assert.That(options.Value<Boolean>("ok"),                                                              Is.True, $"{options}{Log}");
                    Assert.That(options.Value<String>("currency"),                                                         Is.EqualTo("EUR"));
                    Assert.That(options["rates"]?.Value<String>("perKWh"),                                                 Is.EqualTo("0.6"));
                    Assert.That((options["steps"] as JArray)?.Select(step => $"{step["quantity"]} {step["unit"]}"),       Does.Contain("1 kWh"));
                    Assert.That((options["exchanges"] as JArray)?.Select(exchange => exchange.Value<String>("masterPublicKey")), Is.EqualTo(new[] { EVTalerHub.ExchangeKey }));
                });

                #endregion

                #region A session, and its first offer

                var started = await Post(phone, $"api/sessions/{session}/evtaler", new JObject(
                                                      new JProperty("exchange", EVTalerHub.ExchangeKey),
                                                      new JProperty("step",     new JObject(new JProperty("quantity", "1"),
                                                                                            new JProperty("unit",     "kWh"))),
                                                      // As the page sends it: a plain decimal in the currency of the tariff.
                                                      new JProperty("cap",      "10.00")
                                                  ));

                Assert.That(started.Value<Boolean>("ok"), Is.True, $"{started}{Log}");

                var key     = started.Value<String>("key")!;
                var offer1  = (started["events"] as JArray)!.OfType<JObject>().Single();

                Assert.Multiple(() => {
                    Assert.That(started.Value<String>("state"),            Is.EqualTo("evTaler"));
                    Assert.That(offer1.Value<String>("type"),              Is.EqualTo("offer"));
                    Assert.That(offer1.Value<Int32>("step"),               Is.EqualTo(1));
                    Assert.That(offer1.Value<String>("amount"),            Is.EqualTo("EUR:0.60"));
                    Assert.That(offer1.Value<String>("talerPayURI"),       Does.StartWith("taler://pay/"));
                });

                // The page shows the session, and nobody else sells the EVSE.
                Assert.That((await Get(phone, $"api/sessions/{session}")).Value<String>("state"), Is.EqualTo("evTaler"));

                using (var other = Phone())
                {
                    var busy = await Post(other, "api/check", new JObject(new JProperty("payId", PayId), new JProperty("evseId", "1"), new JProperty("totp", Uri.UnescapeDataString(scanned.Query.Split("totp=")[1]))));
                    Assert.That(busy.Value<String>("reason"), Is.EqualTo("busy").Or.EqualTo("expired"), busy.ToString());
                }

                #endregion

                #region Paid: the station charges, and the signed start is told

                var seen = new List<JObject> { offer1 };

                async Task<List<JObject>> UntilEvent(String Type, Int32 Seconds = 30)
                {

                    var deadline = DateTimeOffset.UtcNow.AddSeconds(Seconds);

                    while (DateTimeOffset.UtcNow < deadline)
                    {

                        if (seen.Any(json => json.Value<String>("type") == Type))
                            return seen;

                        var events = await Get(phone, $"api/sessions/{session}/evtaler/events?after={seen.Count}&timeoutMs=2000");

                        Assert.That(events.Value<Boolean>("ok"), Is.True, events.ToString());

                        seen.AddRange((events["events"] as JArray)!.OfType<JObject>());

                    }

                    Assert.Fail($"No '{Type}' event came: {String.Join(", ", seen.Select(json => json["type"]))}{Log}");
                    return seen;

                }

                hub.Merchant.Pay(offer1.Value<String>("orderId")!);

                await UntilEvent("paid");
                await UntilEvent("meterValue");

                var startValue = seen.First(json => json.Value<String>("type") == "meterValue");

                Assert.Multiple(() => {
                    Assert.That(startValue.Value<String>("at"),                                         Is.EqualTo("start"));
                    Assert.That(startValue["signedMeterValue"]?.Value<String>("encodingMethod"),        Is.EqualTo("OCMF"));
                });

                await Until(() => OnTheDisplay["session"]?.Type == JTokenType.Object, "The station charging");

                #endregion

                #region Stopped with the key, and settled

                var notYours = await Post(phone, $"api/sessions/{session}/evtaler/stop", new JObject(new JProperty("key", "not-the-key")));
                Assert.That(notYours.Value<String>("reason"), Is.EqualTo("notYours"));

                var stopping = await Post(phone, $"api/sessions/{session}/evtaler/stop", new JObject(new JProperty("key", key)));
                Assert.That(stopping.Value<Boolean>("ok"), Is.True, stopping.ToString());

                await UntilEvent("settlement", Seconds: 60);

                var types       = seen.Select(json => json.Value<String>("type")).ToArray();
                var stopped     = seen.First(json => json.Value<String>("type") == "stopped");
                var settlement  = seen.Last();

                Assert.Multiple(() => {
                    Assert.That(types,                                                  Is.EqualTo(new[] { "offer", "paid", "meterValue", "meterValue", "stopped", "settlement" }), String.Join(Environment.NewLine, seen));
                    Assert.That(seen.Select(json => json.Value<Int32>("seq")),          Is.EqualTo(Enumerable.Range(1, seen.Count)));
                    Assert.That(stopped.Value<String>("reason"),                        Is.EqualTo(EVTalerStopReasons.Driver));
                    Assert.That(settlement["statement"]?.Value<String>("price"),        Is.EqualTo("0.24"), settlement.ToString());
                    Assert.That(settlement["statement"]?.Value<String>("paid"),         Is.EqualTo("0.60"));
                    Assert.That(settlement["refunds"]?[0]?.Value<String>("amount"),     Is.EqualTo("EUR:0.36"));
                    Assert.That(hub.Merchant.Orders[offer1.Value<String>("orderId")!].Refunded, Is.EqualTo(0.36m));
                });

                var ended = await Get(phone, $"api/sessions/{session}/evtaler/events?after={seen.Count}");
                Assert.That(ended.Value<Boolean>("ended"), Is.True, ended.ToString());

                // The EVSE is sold again.
                await Until(() => csms.EVTalerPageSessions.All(page => page.StoppedAt.HasValue), "The EV Taler session letting go of the EVSE");

                #endregion

                TestContext.Out.WriteLine(Log);

            }
            finally
            {
                TestStations.ForgetIssuingCAs(AuthoritiesOf(pki));
                TestStations.Remove(pki);
            }

        }

        #endregion

        #region AnOlderPriceThanSeen_IsNotSold_ByAServerThatStayedBehind()

        /// <summary>
        /// A price stated without an end is valid until the next one, so a
        /// server of the roaming network that never got the next one still
        /// says the old one, validly signed. Once the page has seen the new
        /// price, it passes such a server over and says so in the log; where no
        /// other server answers, EV Taler is not offered rather than sold at the
        /// old price.
        /// </summary>
        [Test]
        public async Task AnOlderPriceThanSeen_IsNotSold_ByAServerThatStayedBehind()
        {

            #region The roaming network, at two servers

            var operatorId  = ChargingStationOperator_Id.Parse($"{csms!.PartyId.CountryCode}*{csms.PartyId.PartyId}");
            var evseId      = EVSE_Id.Parse($"{operatorId}*E{StationName}*1");

            await using var hub = await EVTalerHub.Start(operatorId,
                                                         ChargingStation_Id.Parse($"{operatorId}*S{StationName}"),
                                                         evseId,
                                                         "SNSIGN",
                                                         Convert.FromHexString(SigningMeter.PublicKey),
                                                         0.60m);

            using var servers = new EVTalerHub.TwoServers(hub);

            var keyFile = Path.Combine(directory, "evtaler-settlement.key.pem");
            hub.WriteSettlementKey(keyFile);
            hub.StatePrice(evseId, 0.65m);

            configuration["webPayments"]!["evTaler"] = new Newtonsoft.Json.Linq.JObject(
                                                           new Newtonsoft.Json.Linq.JProperty("trustAnchor",          hub.TrustAnchorAt(servers.First, servers.Second)),
                                                           new Newtonsoft.Json.Linq.JProperty("operatorId",           operatorId.ToString()),
                                                           new Newtonsoft.Json.Linq.JProperty("merchantURL",          EVTalerHub.MerchantURL),
                                                           new Newtonsoft.Json.Linq.JProperty("merchantAccessToken",  EVTalerHub.AccessToken),
                                                           new Newtonsoft.Json.Linq.JProperty("settlementKeyFile",    keyFile)
                                                       );

            await csms.DisposeAsync();
            csms = null;
            csms = await InteropHelpers.StartedAgain(() => StartedCSMS(Again: true));

            csms.EVTalerMerchantHandler  = hub.Merchant;
            csms.EVTalerProofHandler     = servers;
            // Every question asks the servers.
            csms.EVTalerProofLifetime    = TimeSpan.Zero;

            #endregion

            await AStationThatDials("OCPP2.1");

            using var phone = Phone();

            var session = await ScannedAndChecked(phone);

            async Task<String?> PriceNow()
            {
                var options = await Get(phone, $"api/sessions/{session}/evtaler");
                return options["rates"]?.Value<String>("perKWh") ?? options.Value<String>("reason");
            }

            Boolean PassedOver()
                => csmsSaid.Any(message => message.StartsWith($"'{servers.First}'", StringComparison.Ordinal) &&
                                           message.Contains("is passed over"));

            Assert.That(await PriceNow(), Is.EqualTo("0.65"), Log);

            // The next price reaches the second server alone, and the page sees it there.
            servers.FirstIsBehind  = true;
            hub.StatePrice(evseId, 0.79m);
            servers.FirstIsDown    = true;

            var price = await PriceNow();

            Assert.Multiple(() => {
                Assert.That(price,             Is.EqualTo("0.79"), Log);
                Assert.That(PassedOver(),      Is.False, "a server out of reach is not one that stayed behind");
            });

            // The first one is back, and says the old price.
            servers.FirstIsDown    = false;

            price = await PriceNow();

            Assert.Multiple(() => {
                Assert.That(price,             Is.EqualTo("0.79"), "sold at the price of the server that stayed behind");
                Assert.That(PassedOver(),      Is.True, Log);
            });

            // Nobody else answers: no EV Taler, rather than the old price.
            servers.SecondIsDown   = true;

            Assert.That(await PriceNow(), Is.EqualTo("evTalerFailed"), Log);

            // It caught up.
            servers.FirstIsBehind  = false;

            Assert.That(await PriceNow(), Is.EqualTo("0.79"), Log);

        }

        #endregion

        #region AnOlderPriceThanSeen_IsNotSold_AfterARestart_UntilItIsForgottenByHand()

        /// <summary>
        /// What was seen outlives a restart: the server that stayed behind is
        /// the only one the restarted CSMS reaches, and its old price is passed
        /// over as before. Forgotten by hand - for an operator that began
        /// counting its prices anew -, the first valid answer is taken again.
        /// </summary>
        [Test]
        public async Task AnOlderPriceThanSeen_IsNotSold_AfterARestart_UntilItIsForgottenByHand()
        {

            #region The roaming network, at two servers

            var operatorId  = ChargingStationOperator_Id.Parse($"{csms!.PartyId.CountryCode}*{csms.PartyId.PartyId}");
            var evseId      = EVSE_Id.Parse($"{operatorId}*E{StationName}*1");

            await using var hub = await EVTalerHub.Start(operatorId,
                                                         ChargingStation_Id.Parse($"{operatorId}*S{StationName}"),
                                                         evseId,
                                                         "SNSIGN",
                                                         Convert.FromHexString(SigningMeter.PublicKey),
                                                         0.60m);

            using var servers = new EVTalerHub.TwoServers(hub);

            var keyFile = Path.Combine(directory, "evtaler-settlement.key.pem");
            hub.WriteSettlementKey(keyFile);
            hub.StatePrice(evseId, 0.65m);

            configuration["webPayments"]!["evTaler"] = new Newtonsoft.Json.Linq.JObject(
                                                           new Newtonsoft.Json.Linq.JProperty("trustAnchor",          hub.TrustAnchorAt(servers.First, servers.Second)),
                                                           new Newtonsoft.Json.Linq.JProperty("operatorId",           operatorId.ToString()),
                                                           new Newtonsoft.Json.Linq.JProperty("merchantURL",          EVTalerHub.MerchantURL),
                                                           new Newtonsoft.Json.Linq.JProperty("merchantAccessToken",  EVTalerHub.AccessToken),
                                                           new Newtonsoft.Json.Linq.JProperty("settlementKeyFile",    keyFile)
                                                       );

            async Task Restarted()
            {

                await csms!.DisposeAsync();
                csms = null;
                csms = await InteropHelpers.StartedAgain(() => StartedCSMS(Again: true));

                csms.EVTalerMerchantHandler  = hub.Merchant;
                csms.EVTalerProofHandler     = servers;
                // Every question asks the servers.
                csms.EVTalerProofLifetime    = TimeSpan.Zero;

            }

            await Restarted();

            #endregion

            await AStationThatDials("OCPP2.1");

            using var phone = Phone();

            var session = await ScannedAndChecked(phone);

            async Task<String?> PriceNow()
            {
                var options = await Get(phone, $"api/sessions/{session}/evtaler");
                return options["rates"]?.Value<String>("perKWh") ?? options.Value<String>("reason");
            }

            Assert.That(await PriceNow(), Is.EqualTo("0.65"), Log);

            // The next price reaches the second server alone, and the page sees it there.
            servers.FirstIsBehind  = true;
            hub.StatePrice(evseId, 0.79m);
            servers.FirstIsDown    = true;

            Assert.That(await PriceNow(), Is.EqualTo("0.79"), Log);

            // The CSMS starts anew, and reaches the one that stayed behind alone.
            servers.FirstIsDown    = false;
            servers.SecondIsDown   = true;
            csmsSaid.   Clear();
            stationSaid.Clear();

            await Restarted();

            await Until(() => csms!.IsConnected(StationName), "The station dialling the restarted CSMS again", Seconds: 90);

            // The location kept its status over the restart, and says nothing of
            // whether the CSMS heard how the EVSE stands - and a code of an EVSE
            // it never heard of is "invalid". Heard, it gives the EVSE its tariff.
            await Until(() => stationSaid.Any(line => line.StartsWith("The CSMS gave EVSE 1 the tariff")),
                        "The restarted CSMS hearing how the EVSE stands");

            await Until(() => EVSEAtTheLocation(csms!)?.Value<String>("status") == "AVAILABLE" &&
                              OnTheDisplay["qrCode"]?.Type == Newtonsoft.Json.Linq.JTokenType.Object,
                        "The EVSE standing available again, with its QR code");

            session = await ScannedAndChecked(phone);

            var price = await PriceNow();

            Assert.Multiple(() => {
                Assert.That(price,     Is.EqualTo("evTalerFailed"), "sold at the old price after the restart" + Log);
                Assert.That(csmsSaid,  Has.Some.StartsWith($"'{servers.First}'").And.Contains("is passed over"));
            });

            // The other one is back.
            servers.SecondIsDown   = false;

            Assert.That(await PriceNow(), Is.EqualTo("0.79"), Log);

            // Forgotten by hand: the first valid answer is taken, and it is the
            // first server's, whatever it is worth.
            using var console      = new cloud.charging.open.CSMS.CommandLine.CSMSCLI(csms!);

            Assert.That(await console.Execute("evTaler"),                   Has.Some.StartsWith($"{hub.Id}: ").And.Contains("with 1 price statement(s)"));
            Assert.That(await console.Execute($"evTaler forget {hub.Id}"),  Has.Length.EqualTo(1).And.Some.Contains("are forgotten"));
            Assert.That(await PriceNow(),                                   Is.EqualTo("0.65"), Log);

        }

        #endregion

    }

}
