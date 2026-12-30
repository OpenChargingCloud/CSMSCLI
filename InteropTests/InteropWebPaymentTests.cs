/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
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
using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.OCPI;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.CSMS.OCPI;
using cloud.charging.open.CSMS.Tests;
using cloud.charging.open.CSMS.WebPayments;
using cloud.charging.open.ChargingStation.Tests;

using TheCSMS        = cloud.charging.open.CSMS.CSMS;
using TheStation     = cloud.charging.open.ChargingStation.ChargingStation;
using V              = cloud.charging.open.protocols.OCPIv2_3_0;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// A web payment from end to end: the real charging station shows the QR
    /// code, a phone reads it and asks the real CSMS's payment page, pays with
    /// the payment provider of the test bench, and charges - the CSMS starting
    /// the charge on the station over OCPP 2.1, the station charging as a
    /// session of its own, the phone stopping it, the receipt. And what does
    /// not go through: a payment declined, one nobody answers, a station that
    /// is gone, and a CSMS that restarts in the middle of a charge. Another
    /// tariff while it charges: InteropWebPaymentTests.TariffChange.cs.
    /// </summary>
    [TestFixture, NonParallelizable]
    public partial class InteropWebPaymentTests
    {

        #region Data

        private const String  CSMSName     = "csms-01";
        private const String  StationName  = "cs001";
        private const String  ThePassword  = "what-the-station-signs-in-with-here";
        private const String  PayId        = "DE*GEF*S1";
        private const String  Secret       = "a-shared-secret-of-the-station";
        private const String  TariffId     = "ADHOC";

        private String       directory      = "";
        private JObject      configuration  = default!;
        private TheCSMS?     csms;
        private TheStation?  station;

        private readonly ConcurrentQueue<String>  csmsSaid     = new ();
        private readonly ConcurrentQueue<String>  stationSaid  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task StartTheCSMS()
        {

            directory = TestCSMSs.TemporaryDirectory("interop-web-payments");
            csmsSaid.   Clear();
            stationSaid.Clear();

            configuration = new JObject(
                                new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                                new JProperty("ocpp", new JObject(new JProperty("nodeId", CSMSName))),
                                new JProperty("ocpi", new JObject(new JProperty("versions", new JArray("2.2.1", "2.3.0")))),
                                new JProperty("webSocketServer", new JObject(
                                    new JProperty("enabled",               true),
                                    new JProperty("address",               "127.0.0.1"),
                                    new JProperty("port",                  TestPorts.Free().ToUInt16()),
                                    new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                    new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp1.6"))
                                )),
                                new JProperty("webPayments", new JObject(
                                    new JProperty("enabled",                true),
                                    new JProperty("address",                "127.0.0.1"),
                                    new JProperty("port",                   TestPorts.Free().ToUInt16()),
                                    new JProperty("paymentProvider",        "fake"),
                                    new JProperty("paymentTimeoutSeconds",  10),
                                    new JProperty("stations",               new JArray(
                                        new JObject(
                                            new JProperty("payId",         PayId),
                                            new JProperty("station",       StationName),
                                            new JProperty("sharedSecret",  Secret),
                                            new JProperty("tariffId",      TariffId)
                                        )
                                    ))
                                ))
                            );

            csms = await StartedCSMS();

            Assert.That(csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationName), ThePassword, null, I18NString.Create("The charging station"), out var error),
                        Is.True, error);

            // The station at a location, sold at an ad hoc price of 49 cents a kWh.
            Assert.That((await csms.AddLocationAsync(new JObject(
                             new JProperty("version",     "2.3.0"),
                             new JProperty("id",          "LOC1"),
                             new JProperty("name",        "Am Markt"),
                             new JProperty("address",     "Markt 1"),
                             new JProperty("city",        "Jena"),
                             new JProperty("postalCode",  "07743"),
                             new JProperty("country",     "DEU"),
                             new JProperty("latitude",    50.927054),
                             new JProperty("longitude",   11.5892372),
                             new JProperty("timeZone",    "Europe/Berlin"),
                             new JProperty("stations",    new JArray(StationName))
                         ))).Success, Is.True);

            var added = await csms.OCPIVersions.OfType<OCPIv2_3_0>().Single().CommonAPI.AddTariff(
                                  new V.Tariff(
                                      csms.PartyId.CountryCode,
                                      csms.PartyId.PartyId,
                                      Tariff_Id.Parse(TariffId),
                                      Currency.EUR,
                                      [ new V.TariffElement(new V.PriceComponent(TariffDimension.ENERGY, 0.49m, 19m)) ],
                                      V.TaxIncluded.Yes,
                                      TariffType.AD_HOC_PAYMENT
                                  )
                              );

            Assert.That(added.IsSuccess, Is.True, added.ErrorResponse);

        }

        /// <summary>
        /// The CSMS, on the ports it had before where it is started again: the
        /// station dials the one, the phone keeps the address of the other.
        /// </summary>
        private async Task<TheCSMS> StartedCSMS(Boolean Again = false)
        {

            var started = await InteropHelpers.StartedCSMS(Path.Combine(directory, "csms"), configuration, Again);

            configuration["webSocketServer"]!["port"] = started.OCPPServerSettings.TCPPort!.Value.ToUInt16();
            configuration["webPayments"]!    ["port"] = started.WebPaymentPort!.Value.ToUInt16();

            started.Log.OnLogged += entry => csmsSaid.Enqueue(entry.Message);

            return started;

        }

        [TearDown]
        public async Task StopBoth()
        {

            if (station is not null)
                try { await station.DisposeAsync(); } catch { }

            if (csms is not null)
                try { await csms.DisposeAsync(); } catch { }

            station = null;
            csms    = null;

            TestCSMSs.Remove(directory);

        }

        #endregion

        #region (private) The station

        /// <summary>
        /// The station, with one EVSE and its QR code, dialling the CSMS over
        /// OCPP 2.1, or the version given - and standing available at the
        /// CSMS's location.
        /// </summary>
        private async Task AStationThatDials(String Version = "OCPP2.1")
        {

            var stationDirectory  = Path.Combine(directory, "station");
            var stationConfig     = TestStations.Offline;

            stationConfig.Add(new JProperty("evses", new JArray(
                new JObject(
                    new JProperty("id",                 1),
                    new JProperty("connectors",         new JArray("sType2")),
                    new JProperty("maxPower_kW",        22.0),
                    new JProperty("operative",          true),
                    new JProperty("physicalReference",  "A")
                )
            )));

            // The code on the display leads to the CSMS's payment page, with
            // the secret the CSMS checks it against.
            stationConfig.Add(new JProperty("webPayments", new JObject(
                new JProperty("enabled",          true),
                new JProperty("urlTemplate",      $"http://127.0.0.1:{csms!.WebPaymentPort!.Value.ToUInt16()}/p/{PayId}/{{evseId}}?totp={{TOTP}}"),
                new JProperty("validitySeconds",  30),
                new JProperty("totpLength",       12),
                new JProperty("sharedSecret",     Secret)
            )));

            var made = TestStations.New(stationDirectory, stationConfig);

            void Follow(TheStation one)
                => one.Log.OnLogged += entry => stationSaid.Enqueue(entry.Message);

            Follow(made);

            Assert.That(made.Connections.TryAddPasswordAuthentication(User_Id.Parse(StationName), ThePassword, I18NString.Create("CSMS login"), out var login, out var error),
                        Is.True, error);

            Assert.That(made.Connections.TryAddConnection(I18NString.Create($"The CSMS, {Version}"),
                                                          org.GraphDefined.Vanaheimr.Hermod.HTTP.URL.Parse($"ws://127.0.0.1:{csms.OCPPServerSettings.TCPPort}/{StationName}"),
                                                          "CSMS", true, login, null,
                                                          out _, out error,
                                                          OCPPVersion: Version),
                        Is.True, error);

            station = await InteropHelpers.Booted(made, stationDirectory, Follow);

            await Until(() => csms.IsConnected(StationName), "The CSMS taking the station for connected");

            await Until(() => EVSEAtTheLocation(csms)?.Value<String>("status") == "AVAILABLE",
                        "The station's EVSE standing available at the CSMS's location");

        }

        private static JObject? EVSEAtTheLocation(TheCSMS CSMS)

            => (CSMS.OCPIVersions.OfType<OCPIv2_3_0>().Single().Locations.
                     FirstOrDefault(location => location.Value<String>("id") == "LOC1")?["evses"] as JArray)?.
                   OfType<JObject>().
                   FirstOrDefault(evse => evse.Value<String>("uid") == $"{StationName}-1");

        /// <summary>
        /// EVSE 1, as the station's display shows it.
        /// </summary>
        private JObject OnTheDisplay
            => (JObject) station!.KioskJSON()["evses"]![0]!;

        #endregion

        #region (private) The phone

        private HttpClient Phone(TheCSMS? CSMS = null)

            => new () {
                   BaseAddress = new Uri($"http://127.0.0.1:{(CSMS ?? csms)!.WebPaymentPort!.Value.ToUInt16()}/")
               };

        /// <summary>
        /// The phone reads the QR code on the display and asks the CSMS's page
        /// what it says: the session the page goes on with.
        /// </summary>
        private async Task<String> ScannedAndChecked(HttpClient Phone)
        {

            var qrCode = OnTheDisplay["qrCode"]?.Value<String>("url");

            Assert.That(qrCode, Is.Not.Null, $"the display shows no QR code: {OnTheDisplay.ToString(Formatting.None)}{Log}");

            var scanned  = new Uri(qrCode!);

            // What the page reads out of it: /p/{payId}/{evseId}?totp=...
            var path     = scanned.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var totp     = scanned.Query.TrimStart('?').Split('&').
                               Select (pair => pair.Split('=', 2)).
                               Single (pair => pair[0] == "totp")[1];

            Assert.That(path, Has.Length.EqualTo(3));
            Assert.That(path[0], Is.EqualTo("p"));
            Assert.That(scanned.Port, Is.EqualTo(Phone.BaseAddress!.Port), "the code leads elsewhere than to the CSMS's payment page");

            // The page the code opens is the payment page.
            Assert.That(await Phone.GetStringAsync(scanned.PathAndQuery), Does.Contain("id=\"pay\""));

            var check = await Post(Phone, "api/check", new JObject(
                                                           new JProperty("payId",   Uri.UnescapeDataString(path[1])),
                                                           new JProperty("evseId",  Uri.UnescapeDataString(path[2])),
                                                           new JProperty("totp",    Uri.UnescapeDataString(totp))
                                                       ));

            Assert.That(check.Value<Boolean>("ok"),                     Is.True, check.ToString());
            Assert.That(check["tariff"]?.Value<String>("id"),           Is.EqualTo(TariffId));
            Assert.That(check["payment"]?.Value<Boolean>("available"),  Is.True, check.ToString());

            return check.Value<String>("session")!;

        }

        private static async Task<JObject> Post(HttpClient Phone, String Path, JObject? Body = null)
        {

            var response = await Phone.PostAsync(Path, new StringContent((Body ?? new JObject()).ToString(), Encoding.UTF8, "application/json"));

            return Parse(await response.Content.ReadAsStringAsync());

        }

        private static async Task<JObject> Get(HttpClient Phone, String Path)

            => Parse(await Phone.GetStringAsync(Path));

        private static JObject Parse(String JSON)
        {

            using var reader = new JsonTextReader(new StringReader(JSON)) {
                                   FloatParseHandling  = FloatParseHandling.Decimal,
                                   DateParseHandling   = DateParseHandling.None
                               };

            return JObject.Load(reader);

        }

        /// <summary>
        /// The phone pays: the session, the key that stops it, the payment at
        /// the provider.
        /// </summary>
        private static async Task<(String Key, String Payment)> Paid(HttpClient Phone, String Session)
        {

            var paid = await Post(Phone, $"api/sessions/{Session}/pay");

            Assert.That(paid.Value<String>("state"),     Is.EqualTo("paying"), paid.ToString());
            Assert.That(paid.Value<String>("redirect"),  Does.StartWith("/fakepsp/"));

            return (paid.Value<String>("key")!, paid.Value<String>("redirect")!["/fakepsp/".Length..]);

        }

        private async Task<JObject> StateOf(HttpClient Phone, String Session, String State, Int32 Seconds = 30)
        {

            JObject? view = null;

            await InteropHelpers.UntilAsync(async () => {
                                                view = await Get(Phone, $"api/sessions/{Session}");
                                                return view.Value<String>("state") == State;
                                            },
                                            () => $"The session standing '{State}' (it stood '{view?.Value<String>("state")}', failure '{view?.Value<String>("failure")}')",
                                            () => Log,
                                            Seconds,
                                            // As often as a page asks, not as often as a loop can.
                                            Every: TimeSpan.FromSeconds(1));

            return view!;

        }

        private FakeWebPaymentProvider Provider(TheCSMS? CSMS = null)
            => (FakeWebPaymentProvider) (CSMS ?? csms)!.WebPaymentProvider!;

        #endregion

        #region (private) Log / Until

        private String Log
            => $"{Environment.NewLine}--- the CSMS:{Environment.NewLine}{String.Join(Environment.NewLine, csmsSaid.TakeLast(60))}" +
               $"{Environment.NewLine}--- the station:{Environment.NewLine}{String.Join(Environment.NewLine, stationSaid.TakeLast(60))}";

        private Task Until(Func<Boolean> Condition, String What, Int32 Seconds = 30, TimeSpan? Every = null)
            => InteropHelpers.Until(Condition, What, () => Log, Seconds, Every ?? TimeSpan.FromMilliseconds(100));

        #endregion


        #region TheDisplayShowsThePriceOfThePaymentPage()

        /// <summary>
        /// Over OCPP 2.1 the CSMS gives the station the ad hoc tariff of its
        /// payment page with SetDefaultTariff, net with its VAT, and the
        /// station's display shows the price the phone shows: 49 cents a kWh
        /// with 19 % VAT in it. A change of the OCPI tariff is on the display
        /// too.
        /// </summary>
        [Test]
        public async Task TheDisplayShowsThePriceOfThePaymentPage()
        {

            await AStationThatDials("OCPP2.1");

            await Until(() => OnTheDisplay["tariff"]?["energy"]?["gross"]?.Value<Decimal>() == 0.49m,
                        "The display showing the price of the payment page");

            var tariff = (JObject) OnTheDisplay["tariff"]!;

            Assert.Multiple(() => {
                Assert.That(tariff.Value<String>("id"),                  Does.StartWith($"{TariffId}@"));
                Assert.That(tariff.Value<String>("currency"),            Is.EqualTo("EUR"));
                Assert.That(tariff["energy"]!["vat"]!.Values<Decimal>(), Is.EqualTo(new[] { 19m }));
            });

            var changed = await csms!.OCPIVersions.OfType<OCPIv2_3_0>().Single().CommonAPI.AddOrUpdateTariff(
                                    new V.Tariff(
                                        csms.PartyId.CountryCode,
                                        csms.PartyId.PartyId,
                                        Tariff_Id.Parse(TariffId),
                                        Currency.EUR,
                                        [ new V.TariffElement(new V.PriceComponent(TariffDimension.ENERGY, 0.59m, 19m)) ],
                                        V.TaxIncluded.Yes,
                                        TariffType.AD_HOC_PAYMENT,
                                        LastUpdated: DateTimeOffset.UtcNow.AddMinutes(1)
                                    )
                                );

            Assert.That(changed.IsSuccess, Is.True, changed.ErrorResponse);

            await Until(() => OnTheDisplay["tariff"]?["energy"]?["gross"]?.Value<Decimal>() == 0.59m,
                        "The display showing the changed price");

        }

        #endregion

        #region FromTheQRCodeToTheReceipt(Version)

        /// <summary>
        /// From the code on the display to the receipt - over OCPP 2.1, and
        /// over OCPP 1.6 with the vendor DataTransfers and
        /// RemoteStart/StopTransaction.
        /// </summary>
        [TestCase("OCPP2.1")]
        [TestCase("OCPP1.6")]
        public async Task FromTheQRCodeToTheReceipt(String Version)
        {

            await AStationThatDials(Version);

            using var phone = Phone();

            var session          = await ScannedAndChecked(phone);
            var (key, payment)   = await Paid(phone, session);

            // While the phone pays, the station holds the EVSE for it.
            await Until(() => OnTheDisplay["payment"]?.Type == JTokenType.Object, "The display saying that somebody pays");
            Assert.That(OnTheDisplay["qrCode"]?.Type, Is.Not.EqualTo(JTokenType.Object), "a code to pay with was shown to the next one");

            // The provider says yes: the CSMS starts the charge on the station.
            var accepted = await Post(phone, $"api/psp/fake/{payment}", new JObject(new JProperty("decision", "accept")));
            Assert.That(accepted.Value<Boolean>("ok"), Is.True, accepted.ToString());

            var charging = await StateOf(phone, session, "charging");
            Assert.That(charging["charging"]?.Value<Boolean>("canStop"), Is.True);

            // A session of the station's own, paid for on the spot.
            Assert.That(OnTheDisplay["session"]?.Value<String>("method"),  Is.EqualTo("AdHoc"), OnTheDisplay.ToString(Formatting.None));
            Assert.That(OnTheDisplay["payment"]?.Type,                      Is.Not.EqualTo(JTokenType.Object));

            var transaction = station!.Transactions.RunningAt(1);
            Assert.That(transaction,                Is.Not.Null);
            Assert.That(transaction!.TokenType,     Is.EqualTo("Central"));

            // OCPP 1.6 has no id of a remote start: the token says it.
            if (Version == "OCPP2.1")
                Assert.That(transaction.RemoteStartId, Is.Not.Null);
            else
                Assert.That(transaction.Token, Has.Length.LessThanOrEqualTo(20).And.StartWith("WP"));

            // Somebody else's key stops nothing; the phone's does.
            Assert.That((await Post(phone, $"api/sessions/{session}/stop", new JObject(new JProperty("key", "not-the-key")))).Value<String>("reason"),
                        Is.EqualTo("notYours"));

            var stopping = await Post(phone, $"api/sessions/{session}/stop", new JObject(new JProperty("key", key)));
            Assert.That(stopping.Value<Boolean>("ok"), Is.True, stopping.ToString());

            var ended = await StateOf(phone, session, "ended");

            Assert.That(OnTheDisplay["session"]?.Type,  Is.Not.EqualTo(JTokenType.Object), "the station charges on");

            // The receipt: the station reads no meter, so nothing was charged
            // for - and what was held is let go of, not taken at nought.
            var receipt = (await Get(phone, $"api/sessions/{session}/receipt"))["receipt"]!;

            Assert.That(receipt.Value<String>("tariffId"),  Is.EqualTo(TariffId));
            Assert.That(receipt.Value<Decimal>("cost"),     Is.EqualTo(0m));
            Assert.That(receipt.Value<Decimal>("captured"), Is.EqualTo(0m));
            Assert.That(receipt["settlement"]?.Type,        Is.EqualTo(JTokenType.Object), "settled line by line, by the OCPI tariff it was paid for at");
            Assert.That(ended["receipt"]?.Type,             Is.EqualTo(JTokenType.Object));

            // Why it ended, as the station told the CSMS: stopped from afar.
            // The station itself lets go of a transaction once its end was
            // taken, so it is asked of the receipt.
            Assert.That(receipt.Value<String>("stoppedReason"), Is.EqualTo("Remote"));

            await Until(() => Provider().Get(payment)?.State == "cancelled", "The CSMS letting go of what was held");

            TestContext.Out.WriteLine(Log);

        }

        #endregion

        #region ADeclinedPaymentGivesTheEVSEFree(Version)

        [TestCase("OCPP2.1")]
        [TestCase("OCPP1.6")]
        public async Task ADeclinedPaymentGivesTheEVSEFree(String Version)
        {

            await AStationThatDials(Version);

            using var phone = Phone();

            var session         = await ScannedAndChecked(phone);
            var (_, payment)    = await Paid(phone, session);

            await Until(() => OnTheDisplay["payment"]?.Type == JTokenType.Object, "The display saying that somebody pays");

            await Post(phone, $"api/psp/fake/{payment}", new JObject(new JProperty("decision", "decline")));

            var failed = await StateOf(phone, session, "failed");
            Assert.That(failed.Value<String>("failure"), Is.EqualTo("declined"));

            // The station was told, and shows the code again.
            await Until(() => OnTheDisplay["payment"]?.Type != JTokenType.Object, "The station giving the EVSE free");
            await Until(() => OnTheDisplay["qrCode"]?.Type  == JTokenType.Object, "The display showing the QR code again");

            Assert.That(station!.Transactions.All, Is.Empty, "a declined payment started a charge");

        }

        #endregion

        #region APaymentNobodyAnswersRunsOut()

        [Test]
        public async Task APaymentNobodyAnswersRunsOut()
        {

            await AStationThatDials();

            using var phone = Phone();

            var session         = await ScannedAndChecked(phone);
            var (_, payment)    = await Paid(phone, session);

            await Until(() => OnTheDisplay["payment"]?.Type == JTokenType.Object, "The display saying that somebody pays");

            // Ten seconds, as configured; the provider never says a word.
            var failed = await StateOf(phone, session, "failed", Seconds: 40);

            Assert.That(failed.Value<String>("failure"),  Is.EqualTo("timeout"));
            Assert.That(Provider().Get(payment)?.State,   Is.EqualTo("cancelled"));

            await Until(() => OnTheDisplay["payment"]?.Type != JTokenType.Object, "The station giving the EVSE free");

            Assert.That(station!.Transactions.All, Is.Empty);

        }

        #endregion

        #region AStationThatIsGoneIsNotPaidFor()

        [Test]
        public async Task AStationThatIsGoneIsNotPaidFor()
        {

            await AStationThatDials();

            using var phone = Phone();

            var session = await ScannedAndChecked(phone);

            // The station goes away between the check and the payment.
            await station!.DisposeAsync();
            station = null;

            await Until(() => !csms!.IsConnected(StationName), "The CSMS noticing the station is gone");

            var paid = await Post(phone, $"api/sessions/{session}/pay");

            Assert.That(paid.Value<String>("reason"),  Is.EqualTo("offline"), paid.ToString());
            Assert.That(Provider().Payments,           Is.Empty, "money was held for a station that cannot start");

        }

        #endregion

        #region AChargeOutlivesARestartOfTheCSMS()

        [Test]
        public async Task AChargeOutlivesARestartOfTheCSMS()
        {

            await AStationThatDials();

            String session, key;

            using (var phone = Phone())
            {

                session        = await ScannedAndChecked(phone);
                (key, var pay) = await Paid(phone, session);

                await Post(phone, $"api/psp/fake/{pay}", new JObject(new JProperty("decision", "accept")));
                await StateOf(phone, session, "charging");

            }

            // The CSMS goes down in the middle of the charge, and comes back.
            await csms!.DisposeAsync();
            csms = null;

            csms = await InteropHelpers.StartedAgain(() => StartedCSMS(Again: true));

            using var again = Phone();

            var view = await Get(again, $"api/sessions/{session}");
            Assert.That(view.Value<String>("state"),                   Is.EqualTo("charging"), view.ToString());
            Assert.That(view["charging"]?.Value<Boolean>("canStop"),   Is.True);

            await Until(() => csms.IsConnected(StationName), "The station dialling the restarted CSMS again", Seconds: 90);

            // The phone that paid stops it, through the CSMS that restarted.
            var stopping = await Post(again, $"api/sessions/{session}/stop", new JObject(new JProperty("key", key)));
            Assert.That(stopping.Value<Boolean>("ok"), Is.True, stopping.ToString());

            await StateOf(again, session, "ended");

            Assert.That(OnTheDisplay["session"]?.Type, Is.Not.EqualTo(JTokenType.Object), "the station charges on");
            Assert.That((await Get(again, $"api/sessions/{session}/receipt"))["receipt"]?.Type, Is.EqualTo(JTokenType.Object));

        }

        #endregion

        #region ACheaperTariffAppliesToARunningCharge_ADearerOneDoesNot()

        /// <summary>
        /// When the OCPI ad hoc tariff becomes cheaper while a charge is
        /// running over OCPP 2.1, the CSMS sends ChangeTransactionTariff to the
        /// real station, the station accepts and reports TariffChanged, and the
        /// phone sees the lower price. A dearer tariff afterwards does not
        /// change the running charge.
        /// </summary>
        [Test]
        public async Task ACheaperTariffAppliesToARunningCharge_ADearerOneDoesNot()
        {

            await AStationThatDials("OCPP2.1");

            using var phone = Phone();

            var session         = await ScannedAndChecked(phone);
            var (key, payment)  = await Paid(phone, session);

            await Post(phone, $"api/psp/fake/{payment}", new JObject(new JProperty("decision", "accept")));
            await StateOf(phone, session, "charging");

            var ocpi = csms!.OCPIVersions.OfType<OCPIv2_3_0>().Single().CommonAPI;

            // Lower the price from 0.49 to 0.39 EUR/kWh: the CSMS pushes
            // ChangeTransactionTariff to the station and the running session
            // takes over the cheaper tariff once the station reports TariffChanged.
            var cheaper = await ocpi.AddOrUpdateTariff(
                                    new V.Tariff(
                                        csms.PartyId.CountryCode,
                                        csms.PartyId.PartyId,
                                        Tariff_Id.Parse(TariffId),
                                        Currency.EUR,
                                        [ new V.TariffElement(new V.PriceComponent(TariffDimension.ENERGY, 0.39m, 19m)) ],
                                        V.TaxIncluded.Yes,
                                        TariffType.AD_HOC_PAYMENT,
                                        LastUpdated: DateTimeOffset.UtcNow.AddMinutes(1)
                                    )
                                );

            Assert.That(cheaper.IsSuccess, Is.True, cheaper.ErrorResponse);

            Decimal? EnergyGross(JObject? View)
                => (View?["tariff"]?["now"] as JArray)?.
                       OfType<JObject>().
                       FirstOrDefault(component => component.Value<String>("dimension") == "ENERGY")?.
                       Value<Decimal?>("gross");

            JObject? view = null;

            await InteropHelpers.UntilAsync(async () => {
                                                view = await Get(phone, $"api/sessions/{session}");
                                                return EnergyGross(view) == 0.39m;
                                            },
                                            () => $"The running charge taking the cheaper tariff (saw {EnergyGross(view)})",
                                            () => Log,
                                            Seconds: 30,
                                            Every: TimeSpan.FromMilliseconds(500));

            // Raise the price to 0.59 EUR/kWh: the display updates for the next
            // charge, while the running charge keeps 0.39 EUR/kWh.
            var dearer = await ocpi.AddOrUpdateTariff(
                                   new V.Tariff(
                                       csms.PartyId.CountryCode,
                                       csms.PartyId.PartyId,
                                       Tariff_Id.Parse(TariffId),
                                       Currency.EUR,
                                       [ new V.TariffElement(new V.PriceComponent(TariffDimension.ENERGY, 0.59m, 19m)) ],
                                       V.TaxIncluded.Yes,
                                       TariffType.AD_HOC_PAYMENT,
                                       LastUpdated: DateTimeOffset.UtcNow.AddMinutes(2)
                                   )
                               );

            Assert.That(dearer.IsSuccess, Is.True, dearer.ErrorResponse);

            await Until(() => OnTheDisplay["tariff"]?["energy"]?["gross"]?.Value<Decimal>() == 0.59m,
                        "The display showing the dearer default tariff for the next charge");

            Assert.That(EnergyGross(await Get(phone, $"api/sessions/{session}")),
                        Is.EqualTo(0.39m),
                        "A dearer tariff changed a charge that was already running.");

            // Stop and verify receipt.
            var stopping = await Post(phone, $"api/sessions/{session}/stop", new JObject(new JProperty("key", key)));
            Assert.That(stopping.Value<Boolean>("ok"), Is.True, stopping.ToString());

            await StateOf(phone, session, "ended");

            var receipt = (await Get(phone, $"api/sessions/{session}/receipt"))["receipt"];
            Assert.That(receipt?.Type, Is.EqualTo(JTokenType.Object));

            TestContext.Out.WriteLine(Log);

        }

        #endregion

    }

}
