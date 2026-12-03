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

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.WWCP.Node.Certificates;

using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.CSMS.Tests;
using cloud.charging.open.ChargingStation.Tests;
using cloud.charging.open.LocalController.Tests;

using TheCSMS        = cloud.charging.open.CSMS.CSMS;
using TheStation     = cloud.charging.open.ChargingStation.ChargingStation;
using Status         = cloud.charging.open.protocols.WWCP.Node.Connections.ConnectionStatus;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// The basic case, the way round a charging station is usually set up:
    /// the real charging station dials the real CSMS on its station port,
    /// signs in with a password, says that it started, and is asked things
    /// by the CSMS over the line it opened. The station port offers OCPP 2.1
    /// and OCPP 1.6, each served by a node of its own (CSMS.Node16).
    /// </summary>
    [TestFixture, NonParallelizable]
    public class InteropStationDialsTests
    {

        private const String  CSMSName      = "csms-01";
        private const String  StationName   = "cs001";
        private const String  ThePassword   = "what-the-station-signs-in-with-here";

        private String       directory      = "";
        private JObject      configuration  = default!;
        private TheCSMS?     csms;
        private TheStation?  station;
        private TestCA?      ca;
        private String?      stationLogin;

        private readonly ConcurrentQueue<String>  csmsSaid     = new ();
        private readonly ConcurrentQueue<String>  stationSaid  = new ();

        [SetUp]
        public async Task StartTheCSMS()
        {

            directory = TestCSMSs.TemporaryDirectory("interop-station-dials");
            csmsSaid.   Clear();
            stationSaid.Clear();

            configuration = new JObject(
                                new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                                new JProperty("ocpp", new JObject(new JProperty("nodeId", CSMSName))),
                                new JProperty("webSocketServer", new JObject(
                                    new JProperty("enabled",               true),
                                    new JProperty("address",               "127.0.0.1"),
                                    new JProperty("port",                  TestPorts.Free().ToUInt16()),
                                    new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                    new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp1.6"))
                                ))
                            );

            csms = await StartedCSMS();

            Assert.That(csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationName), ThePassword, null, I18NString.Create("The charging station"), out var error),
                        Is.True, error);

        }

        private async Task<TheCSMS> StartedCSMS()
        {

            var started = await TestPorts.StartedOnFreshPorts(() => TestCSMSs.New(Path.Combine(directory, "csms"), configuration));

            // The port is the one the station dials: a CSMS started again
            // must come back on it, not on a fresh one.
            configuration["webSocketServer"]!["port"] = started.OCPPServerSettings.TCPPort!.Value.ToUInt16();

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

            ca?.Dispose();
            ca = null;

            TestCSMSs.Remove(directory);

        }

        private String Log
            => $"{Environment.NewLine}--- the CSMS:{Environment.NewLine}{String.Join(Environment.NewLine, csmsSaid.TakeLast(60))}" +
               $"{Environment.NewLine}--- the station:{Environment.NewLine}{String.Join(Environment.NewLine, stationSaid.TakeLast(60))}";

        private async Task Until(Func<Boolean> Condition, String What, Int32 Seconds = 30)
        {

            var giveUp = DateTimeOffset.UtcNow.AddSeconds(Seconds);

            while (!Condition())
            {
                if (DateTimeOffset.UtcNow > giveUp)
                    Assert.Fail($"{What} did not happen within {Seconds} seconds.{Log}");
                await Task.Delay(50);
            }

        }

        /// <summary>
        /// The station, with one connection to the CSMS written down, booted.
        /// </summary>
        private async Task<String> AStationThatDials(String     Version,
                                                     String     Password     = ThePassword,
                                                     String     Scheme       = "ws",
                                                     TimeSpan?  Retry        = null,
                                                     TimeSpan?  RetryMax     = null)
        {

            var stationDirectory  = Path.Combine(directory, "station");
            var made              = TestStations.New(stationDirectory, TestStations.Offline);

            made.Log.OnLogged += entry => stationSaid.Enqueue(entry.Message);

            // How long the station waits before it dials again after a final
            // answer such as a 401: five minutes and at most an hour, unless
            // a test cannot wait that long.
            if (Retry    is not null) made.FinalAnswerRetry     = Retry.Value;
            if (RetryMax is not null) made.FinalAnswerRetryMax  = RetryMax.Value;

            // Over TLS the station believes the authority that issued the
            // certificate of the CSMS's station port, and nothing else.
            if (ca is not null)
                Assert.That(made.Certificates.Import(Encoding.ASCII.GetBytes(ca.Certificate.ExportCertificatePem()),
                                                     CertificateKind.TLSRoot, null, "The operator's authority", null,
                                                     out _, out var rootError),
                            Is.True, rootError);

            Assert.That(made.Connections.TryAddPasswordAuthentication(User_Id.Parse(StationName), Password, I18NString.Create("CSMS login"), out var login, out var error),
                        Is.True, error);

            stationLogin  = login;

            Assert.That(made.Connections.TryAddConnection(I18NString.Create($"The CSMS, OCPP {Version}"),
                                                          org.GraphDefined.Vanaheimr.Hermod.HTTP.URL.Parse($"{Scheme}://127.0.0.1:{csms!.OCPPServerSettings.TCPPort}/{StationName}"),
                                                          "CSMS", true, login, null,
                                                          out var id, out error,
                                                          OCPPVersion: Version),
                        Is.True, error);

            station = await TestStations.Booted(made, stationDirectory);

            return id!;

        }

        private Boolean StationTakesItForConnected(String Id)
            => station!.ConnectionStates.TryGetValue(Id, out var state) && state.Status == Status.Connected;


        [Test]
        public async Task TheStationDialsTheCSMS_IsAcceptedAndAnswersIt()
        {

            var id = await AStationThatDials("OCPP2.1");

            await Until(() => StationTakesItForConnected(id),  "The station taking the CSMS for connected");
            await Until(() => csms!.IsConnected(StationName),  "The CSMS taking the station for connected");

            // The station says that it started, and the CSMS accepts it.
            await Until(() => stationSaid.Any(line => line.Contains("the CSMS accepted this station's OCPP")),
                        "The CSMS accepting the BootNotification of the station");

            Assert.That(csms!.ConnectedStations, Does.Contain(StationName));

            // And the CSMS asks the station something, over the line the
            // station opened.
            var installed = await csms.InstalledOn(StationName);

            Assert.That(installed.Asked, Is.True, $"{installed.Answer} {installed.Detail}{Log}");

            TestContext.Out.WriteLine($"GetInstalledCertificateIds: {installed.Answer} {installed.Detail}");
            TestContext.Out.WriteLine(Log);

        }

        [Test]
        public async Task TheStationDialsTheCSMSInOCPP16_AndIsAccepted()
        {

            var id = await AStationThatDials("OCPP1.6");

            await Until(() => StationTakesItForConnected(id),  "The station taking the CSMS for connected in OCPP 1.6");
            await Until(() => csms!.IsConnected(StationName),  "The CSMS taking the station of OCPP 1.6 for connected");

            // The station says that it started, and the central system of
            // OCPP 1.6 of the CSMS accepts it.
            await Until(() => stationSaid.Any(line => line.Contains("the CSMS accepted this station's OCPP 1.6")),
                        "The CSMS accepting the BootNotification of the station of OCPP 1.6");

            Assert.That(csms!.ConnectedStations, Does.Contain(StationName));

            Assert.That(csms.StationConnections.Single(connection => connection.Station == StationName).OCPPVersion, Is.EqualTo("1.6"));

            // And the CSMS asks the station something in OCPP 1.6, over the
            // line the station opened.
            var installed = await csms.InstalledOn(StationName);

            Assert.That(installed.Asked, Is.True, $"{installed.Answer} {installed.Detail}{Log}");

            TestContext.Out.WriteLine($"GetInstalledCertificateIds: {installed.Answer} {installed.Detail}");
            TestContext.Out.WriteLine(Log);

        }

        [Test]
        public async Task AStationWithTheWrongPasswordIsTurnedAway()
        {

            var id = await AStationThatDials("OCPP2.1", Password: "not-what-the-csms-wrote-down-0");

            await Until(() => station!.ConnectionStates.TryGetValue(id, out var state) && state.Said.Contains("401"),
                        "The station saying that it was turned away");

            Assert.Multiple(() => {
                Assert.That(StationTakesItForConnected(id),  Is.False);
                Assert.That(csms!.IsConnected(StationName),  Is.False);
            });

            TestContext.Out.WriteLine(station!.ConnectionStates[id].Said);

        }

        [Test]
        public async Task AStationTurnedAwayDialsAgain_AndGetsInOnceTheCSMSKnowsIt()
        {

            const String ItsPassword = "what-the-station-was-given-instead";

            var id = await AStationThatDials("OCPP2.1", Password: ItsPassword, Retry: TimeSpan.FromSeconds(1), RetryMax: TimeSpan.FromSeconds(2));

            // Turned away, and said to be tried again rather than given up on.
            await Until(() => stationSaid.Any(line => line.Contains("401") && line.Contains("tried again in")),
                        "The station saying that it was turned away and tries again");

            Assert.That(csms!.IsConnected(StationName), Is.False);

            // The CSMS is told what the station signs in with ...
            Assert.That(csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationName), ItsPassword, null, I18NString.Create("The charging station"), out var error),
                        Is.True, error);

            // ... and the station gets in by itself, at its next attempt.
            await Until(() => StationTakesItForConnected(id),  "The station dialling again and getting in");
            await Until(() => csms.IsConnected(StationName),   "The CSMS taking the station for connected");

            await Until(() => stationSaid.Any(line => line.Contains("the CSMS accepted this station's OCPP")),
                        "The CSMS accepting the BootNotification of the station");

            TestContext.Out.WriteLine(Log);

        }

        [Test]
        public async Task AStationTurnedAwayDialsAtOnceWhenItsPasswordIsCorrected()
        {

            // The wait as it comes: five minutes, longer than this test runs.
            var id = await AStationThatDials("OCPP2.1", Password: "not-what-the-csms-wrote-down-0");

            await Until(() => stationSaid.Any(line => line.Contains("401") && line.Contains("tried again in 5 min")),
                        "The station saying that it was turned away and tries again in five minutes");

            // Somebody gives the station the password the CSMS knows: dialled
            // at once, not after the five minutes.
            Assert.That(station!.Connections.TryUpdateBasicAuthentication(stationLogin, User_Id.Parse(StationName), ThePassword, I18NString.Create("CSMS login"), out var error),
                        Is.True, error);

            await Until(() => StationTakesItForConnected(id),  "The station dialling at once after its password was corrected", Seconds: 20);
            await Until(() => csms!.IsConnected(StationName),  "The CSMS taking the station for connected");

            await Until(() => stationSaid.Any(line => line.Contains("the CSMS accepted this station's OCPP")),
                        "The CSMS accepting the BootNotification of the station");

            TestContext.Out.WriteLine(Log);

        }

        [Test]
        public async Task AStationTurnedAwayDialsAtOnceWhenItsConnectionIsSavedAsItIs()
        {

            const String ItsPassword = "what-the-station-was-given-instead";

            // The wait as it comes: five minutes, longer than this test runs.
            var id = await AStationThatDials("OCPP2.1", Password: ItsPassword);

            await Until(() => stationSaid.Any(line => line.Contains("401") && line.Contains("tried again in 5 min")),
                        "The station saying that it was turned away and tries again in five minutes");

            // The CSMS learns what the station signs in with ...
            Assert.That(csms!.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationName), ItsPassword, null, I18NString.Create("The charging station"), out var error),
                        Is.True, error);

            // ... and somebody saves the station's connection without changing
            // anything in it: dialled at once, not after the five minutes.
            Assert.That(station!.Connections.TryUpdateConnection(id,
                                                                 I18NString.Create("The CSMS, OCPP OCPP2.1"),
                                                                 org.GraphDefined.Vanaheimr.Hermod.HTTP.URL.Parse($"ws://127.0.0.1:{csms.OCPPServerSettings.TCPPort}/{StationName}"),
                                                                 "CSMS", true, stationLogin, null,
                                                                 out error,
                                                                 OCPPVersion: "OCPP2.1"),
                        Is.True, error);

            await Until(() => StationTakesItForConnected(id),  "The station dialling at once after its connection was saved", Seconds: 20);
            await Until(() => csms.IsConnected(StationName),   "The CSMS taking the station for connected");

            await Until(() => stationSaid.Any(line => line.Contains("the CSMS accepted this station's OCPP")),
                        "The CSMS accepting the BootNotification of the station");

            TestContext.Out.WriteLine(Log);

        }

        [Test]
        public async Task AStationWhoseCSMSWasRestartedComesBack()
        {

            var id = await AStationThatDials("OCPP2.1");

            await Until(() => csms!.IsConnected(StationName), "The CSMS taking the station for connected");

            await Until(() => stationSaid.Any(line => line.Contains("the CSMS accepted this station's OCPP")),
                        "The CSMS accepting the BootNotification of the station");

            await csms!.DisposeAsync();
            csms = null;

            await Until(() => !StationTakesItForConnected(id), "The station noticing that its CSMS went away");

            var before = stationSaid.Count(line => line.Contains("the CSMS accepted this station's OCPP"));

            csms = await StartedCSMS();

            await Until(() => csms.IsConnected(StationName), "The station dialling the restarted CSMS again", Seconds: 90);
            await Until(() => StationTakesItForConnected(id), "The station taking the restarted CSMS for connected");

            // Not registered anew: the station did not start again, it only
            // got its line back, and a BootNotification is for a start. The
            // CSMS that came back reaches it all the same.
            var installed = await csms.InstalledOn(StationName);

            Assert.That(installed.Asked, Is.True, $"{installed.Answer} {installed.Detail}{Log}");

            Assert.That(stationSaid.Count(line => line.Contains("the CSMS accepted this station's OCPP")), Is.EqualTo(before), "A BootNotification after a mere reconnect");

            TestContext.Out.WriteLine(Log);

        }

        [Test]
        public async Task TheStationDialsTheCSMSOverTLS_WithAPassword()
        {

            // Another CSMS: whether its station port speaks TLS is decided when
            // it starts, so its certificate is in its store before that.
            await csms!.DisposeAsync();
            csms = null;

            ca = TestCA.Create($"Operator CA {Guid.NewGuid()}", WithIntermediate: true);

            var tlsDirectory = Path.Combine(directory, "csms-tls");
            Directory.CreateDirectory(tlsDirectory);

            {
                var store = TestCSMSs.CertificatesIn(tlsDirectory);

                using var certificate = ca.Sign(TestCSMSs.RequestAServerKey(store), DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

                Assert.That(store.TryAnswerRequest(ca.ChainPEM(certificate), out _, out _, out _, out var addError, out _),
                            Is.True, addError);
            }

            var webSocketServer = (JObject) configuration["webSocketServer"]!;
            webSocketServer["port"]                  = TestPorts.Free().ToUInt16();
            webSocketServer["clientAuthentication"]  = new JArray("httpAuthOverTLS");
            webSocketServer["subprotocols"]          = new JArray("ocpp2.1");
            webSocketServer["reachableAs"]           = new JArray("127.0.0.1");

            csms = await TestPorts.StartedOnFreshPorts(() => TestCSMSs.New(tlsDirectory, configuration));
            csms.Log.OnLogged += entry => csmsSaid.Enqueue(entry.Message);

            Assert.That(csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationName), ThePassword, null, I18NString.Create("The charging station"), out var error),
                        Is.True, error);

            var id = await AStationThatDials("OCPP2.1", Scheme: "wss");

            await Until(() => StationTakesItForConnected(id),  "The station taking the CSMS for connected over TLS");
            await Until(() => csms.IsConnected(StationName),   "The CSMS taking the station for connected over TLS");

            await Until(() => stationSaid.Any(line => line.Contains("the CSMS accepted this station's OCPP")),
                        "The CSMS accepting the BootNotification of the station");

            var installed = await csms.InstalledOn(StationName);

            Assert.That(installed.Asked, Is.True, $"{installed.Answer} {installed.Detail}{Log}");

            TestContext.Out.WriteLine(Log);

        }

    }

}
