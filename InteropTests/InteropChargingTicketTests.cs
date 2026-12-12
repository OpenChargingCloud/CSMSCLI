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
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.OCPI;
using cloud.charging.open.protocols.WWCP.ChargingTickets;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.CSMS.OCPI;
using cloud.charging.open.CSMS.Tests;
using cloud.charging.open.ChargingStation.Tests;
using cloud.charging.open.ChargingStation.Tickets;

using TheCSMS        = cloud.charging.open.CSMS.CSMS;
using TheStation     = cloud.charging.open.ChargingStation.ChargingStation;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// Charging tickets from end to end (white paper "Charging Tickets",
    /// sections 10.8 and 10.11): an EMSP peered with the real CSMS over OCPI
    /// 2.3.0 has a real ticket issuer and signs a real status list; the CSMS
    /// takes both from the EMSP's own API and gives them to the real charging
    /// station; the station checks a real ticket by them, starts on it, and
    /// tells the CSMS - with the evidence, which the CSMS keeps. A ticket the
    /// EMSP took back, and any ticket of an EMSP that names no issuer any
    /// more, the station refuses.
    /// </summary>
    [TestFixture, NonParallelizable]
    public class InteropChargingTicketTests
    {

        #region Data

        private const String  CSMSName     = "csms-01";
        private const String  StationName  = "cs001";
        private const String  ThePassword  = "what-the-station-signs-in-with-here";
        private const String  EMSP         = "DE*GDF";
        private const String  EVSEId       = "DE*GEF*E2*1";

        private String             directory  = "";
        private TheCSMS?           csms;
        private TheStation?        station;
        private TheEMSP?           emsp;

        private readonly ConcurrentQueue<String>  csmsSaid     = new ();
        private readonly ConcurrentQueue<String>  stationSaid  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task StartTheCSMSAndTheEMSP()
        {

            directory = TestCSMSs.TemporaryDirectory("interop-charging-tickets");
            csmsSaid.   Clear();
            stationSaid.Clear();

            emsp = await TheEMSP.Start(TestTickets.MakeIssuer(EMSP));

            var configuration = TestCSMSs.LoopbackPartners(new JObject(
                                    new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                                    new JProperty("ocpp", new JObject(new JProperty("nodeId", CSMSName))),
                                    new JProperty("ocpi", new JObject(new JProperty("versions", new JArray("2.2.1", "2.3.0")))),
                                    new JProperty("webSocketServer", new JObject(
                                        new JProperty("enabled",               true),
                                        new JProperty("address",               "127.0.0.1"),
                                        new JProperty("port",                  TestPorts.Free().ToUInt16()),
                                        new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                        new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp1.6"))
                                    ))
                                ));

            csms = await TestPorts.StartedOnFreshPorts(() => TestCSMSs.New(Path.Combine(directory, "csms"), configuration));

            csms.Log.OnLogged += entry => csmsSaid.Enqueue(entry.Message);

            Assert.That(csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationName), ThePassword, null, I18NString.Create("The charging station"), out var error),
                        Is.True, error);

            var peered = await csms.OCPIVersions.OfType<OCPIv2_3_0>().Single().AddRemoteParty(new RemotePartySpec(
                                   CountryCode.Parse("DE"),
                                   Party_Id.   Parse("GDF"),
                                   Role.EMSP,
                                   "The EMSP of the tickets",
                                   null,
                                   AccessToken.Parse(TheEMSP.TokenOfTheCSMS),
                                   AccessToken.Parse(TheEMSP.Token),
                                   URL.Parse(emsp.VersionsURL)
                               ));

            Assert.That(peered.Success, Is.True, peered.Message);

        }

        [TearDown]
        public async Task StopThemAll()
        {

            if (station is not null)
                try { await station.DisposeAsync(); } catch { }

            if (csms is not null)
                try { await csms.DisposeAsync(); } catch { }

            if (emsp is not null)
                try { await emsp.DisposeAsync(); } catch { }

            station = null;
            csms    = null;
            emsp    = null;

            TestCSMSs.Remove(directory);

        }

        #endregion

        #region (private) The station

        /// <summary>
        /// The station of DE*GEF with an EVSE of an id in the roaming networks
        /// - one that starts charges on tickets by itself -, dialling the CSMS
        /// with the given version of OCPP.
        /// </summary>
        private async Task AStationThatDials(String Version)
        {

            var stationDirectory  = Path.Combine(directory, "station");
            var stationConfig     = TestStations.Offline;

            stationConfig.Add(new JProperty("operator", new JObject(
                new JProperty("name",       "GraphDefined"),
                new JProperty("partyId",    "DE*GEF"),
                new JProperty("country",    "DE"),
                new JProperty("stationId",  "DE*GEF*S2")
            )));

            stationConfig.Add(new JProperty("evses", new JArray(new JObject(
                new JProperty("id",                 1),
                new JProperty("connectors",         new JArray("sType2")),
                new JProperty("maxPower_kW",        22.0),
                new JProperty("operative",          true),
                new JProperty("physicalReference",  "A"),
                new JProperty("evseId",             EVSEId)
            ))));

            var made = TestStations.New(stationDirectory, stationConfig);

            made.Log.OnLogged += entry => stationSaid.Enqueue(entry.Message);

            Assert.That(made.Connections.TryAddPasswordAuthentication(User_Id.Parse(StationName), ThePassword, I18NString.Create("CSMS login"), out var login, out var error),
                        Is.True, error);

            Assert.That(made.Connections.TryAddConnection(I18NString.Create($"The CSMS, {Version}"),
                                                          URL.Parse($"ws://127.0.0.1:{csms!.OCPPServerSettings.TCPPort}/{StationName}"),
                                                          "CSMS", true, login, null,
                                                          out _, out error,
                                                          OCPPVersion: Version),
                        Is.True, error);

            station = await TestStations.Booted(made, stationDirectory);

        }

        /// <summary>
        /// A phone hands the station a ticket: a challenge, and a start request
        /// with it at the EVSE.
        /// </summary>
        private TicketStart Hands(TestTicket Ticket)
        {

            var challenge = station!.IssueTicketChallenge();

            return station.TryStartOnTicket(challenge.Value,
                                            Ticket.Bytes,
                                            TestTickets.StartOf(Ticket, challenge.Value, EVSEId, DateTimeOffset.UtcNow));

        }

        #endregion

        #region (private) Log / Until

        private String Log
            => $"{Environment.NewLine}The CSMS said: {String.Join(" | ", csmsSaid.TakeLast(25))}" +
               $"{Environment.NewLine}The station said: {String.Join(" | ", stationSaid.TakeLast(25))}" +
               $"{Environment.NewLine}The CSMS holds: {csms?.TicketIssuersJSON()}";

        private async Task Until(Func<Boolean> Condition, String What)
        {

            var until = DateTimeOffset.UtcNow + TalkingToTheCSMSTests.Patience;

            while (!Condition())
            {
                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail($"{What} did not happen within {TalkingToTheCSMSTests.Patience.TotalSeconds:0} s.{Log}");
                await Task.Delay(50);
            }

        }

        #endregion


        #region ATicketIsCheckedByWhatTheEMSPGaveTheCSMS(Version)

        /// <summary>
        /// The CSMS takes the EMSP's issuer and status list, and gives them to
        /// the station as it registers. The station starts on a ticket of the
        /// EMSP, and the CSMS keeps the evidence it reports. A second ticket,
        /// taken back in the EMSP's next list, the station refuses as revoked
        /// once the CSMS passed the list on; and once the EMSP names no issuer
        /// any more, a third as of no issuer it holds.
        /// </summary>
        [TestCase("OCPP2.1")]
        [TestCase("OCPP1.6")]
        public async Task ATicketIsCheckedByWhatTheEMSPGaveTheCSMS(String Version)
        {

            var issuer = emsp!.Issuer;

            await csms!.FetchTicketIssuersNow();

            Assert.That(csms.TicketIssuers.SingleOrDefault()?.Fetched, Is.Not.Null, $"The CSMS did not take the EMSP's issuers.{Log}");

            await AStationThatDials(Version);

            await Until(() => station!.IssuersOf(EMSP).Any() && station.StatusListOf(EMSP) is not null,
                        "The station being given the EMSP's issuer and status list");

            #region A ticket: started on, and its evidence at the CSMS

            var ticket   = TestTickets.MakeTicket(issuer, DateTimeOffset.UtcNow);
            var started  = Hands(ticket);

            Assert.That(started.Started, Is.True, $"{started.Reason}: {started.Why}{Log}");

            await Until(() => csms.TicketUses.Any(use => use.Station == StationName && use.Evidence is not null),
                        "The CSMS keeping the start on the ticket with its evidence");

            var use = csms.TicketUses.Single(use => use.Station == StationName);

            Assert.Multiple(() => {
                Assert.That(use.EMSP,                                          Is.EqualTo(EMSP));
                Assert.That(use.Evidence?["ticket"]?.Value<String>(),          Is.EqualTo(Convert.ToBase64String(ticket.Bytes)), "The evidence names another ticket.");
                Assert.That(use.Evidence?["startRequest"]?.Value<String>(),    Is.Not.Null.And.Not.Empty);
                Assert.That(use.Evidence?["challenge"]?.Value<String>(),       Is.Not.Null.And.Not.Empty);
            });

            if (Version == "OCPP2.1")
                Assert.That(use.IdToken, Is.EqualTo(ticket.IdToken).IgnoreCase);

            #endregion

            #region A ticket taken back

            var revoked   = TestTickets.MakeTicket(issuer, DateTimeOffset.UtcNow);
            var issuedAt  = TestTickets.WholeSeconds(DateTimeOffset.UtcNow.AddSeconds(5));

            emsp.Status = TestTickets.SignedList(issuer, issuedAt, revoked.Payload.Id);

            await csms.FetchTicketIssuersNow();

            await Until(() => station!.StatusListOf(EMSP)?.IssuedAt == issuedAt,
                        "The station being given the EMSP's new status list");

            var refused = Hands(revoked);

            Assert.Multiple(() => {
                Assert.That(refused.Started,  Is.False, Log);
                Assert.That(refused.Reason,   Is.EqualTo(TicketRefusal.Revoked), refused.Why);
            });

            #endregion

            #region No issuer any more

            emsp.Issuers = [];

            await csms.FetchTicketIssuersNow();

            await Until(() => !station!.IssuersOf(EMSP).Any(),
                        "The station being told the EMSP has no issuer any more");

            var unknown = Hands(TestTickets.MakeTicket(issuer, DateTimeOffset.UtcNow));

            Assert.Multiple(() => {
                Assert.That(unknown.Started,  Is.False, Log);
                Assert.That(unknown.Reason,   Is.EqualTo(TicketRefusal.UnknownIssuer), unknown.Why);
            });

            #endregion

        }

        #endregion


        #region (private class) TheEMSP

        /// <summary>
        /// The EMSP as the CSMS sees it: its versions and the details of OCPI
        /// 2.3.0, and beside OCPI its own API, with its ticket issuers and its
        /// signed status list for anybody.
        /// </summary>
        private sealed class TheEMSP : IAsyncDisposable
        {

            public const String Token           = "the-emsp-token-for-the-csms";
            public const String TokenOfTheCSMS  = "the-csms-token-for-the-emsp";

            private readonly HTTPServer  server;
            private readonly ClosedPort  port;

            public String            VersionsURL  { get; }
            public TestTicketIssuer  Issuer       { get; }

            /// <summary>The issuers it names: its one, unless told otherwise.</summary>
            public TestTicketIssuer[]  Issuers    { get; set; }

            /// <summary>The status list it signed: none revoked, unless told otherwise.</summary>
            public Byte[]              Status     { get; set; }

            private TheEMSP(HTTPServer Server, ClosedPort Port, String VersionsURL, TestTicketIssuer Issuer)
            {
                this.server       = Server;
                this.port         = Port;
                this.VersionsURL  = VersionsURL;
                this.Issuer       = Issuer;
                this.Issuers      = [ Issuer ];
                this.Status       = TestTickets.SignedList(Issuer, TestTickets.WholeSeconds(DateTimeOffset.UtcNow));
            }

            public static async Task<TheEMSP> Start(TestTicketIssuer Issuer)
            {

                var port    = new ClosedPort();

                port.HandOver();

                var server  = new HTTPServer(IPAddress: IPv4Address.Localhost, TCPPort: port.Number);
                var origin  = $"http://127.0.0.1:{port}";
                var emsp    = new TheEMSP(server, port, $"{origin}/versions", Issuer);
                var api     = server.AddHTTPAPI(HTTPPath.Root);

                api.AddHandler(
                    HTTPPath.Parse("/versions"),
                    request => Task.FromResult(OCPI(request, new JArray(
                                   new JObject(
                                       new JProperty("version",  "2.3.0"),
                                       new JProperty("url",      $"{origin}/versions/2.3.0")
                                   )
                               ))),
                    HTTPMethod.GET
                );

                api.AddHandler(
                    HTTPPath.Parse("/versions/2.3.0"),
                    request => Task.FromResult(OCPI(request, new JObject(
                                   new JProperty("version",    "2.3.0"),
                                   new JProperty("endpoints",  new JArray(
                                       new JObject(
                                           new JProperty("identifier",  "credentials"),
                                           new JProperty("role",        "RECEIVER"),
                                           new JProperty("url",         $"{origin}/2.3.0/credentials")
                                       )
                                   ))
                               ))),
                    HTTPMethod.GET
                );

                api.AddHandler(
                    HTTPPath.Parse("/api/v1/tickets/issuers"),
                    request => Task.FromResult(Answer(request,
                                                      HTTPContentType.Application.JSON_UTF8,
                                                      Encoding.UTF8.GetBytes(new JObject(
                                                          new JProperty("emsp",            EMSP),
                                                          new JProperty("statusLifetime",  86400),
                                                          new JProperty("issuers",         new JArray(emsp.Issuers.Select(issuer => new JObject(
                                                              new JProperty("algorithm",  "ES256"),
                                                              new JProperty("kid",        issuer.KeyIdHex),
                                                              new JProperty("signs",      true),
                                                              new JProperty("subject",    $"CN=Ticket issuer of {EMSP}"),
                                                              new JProperty("pem",        issuer.PEM)
                                                          ))))
                                                      ).ToString()))),
                    HTTPMethod.GET
                );

                api.AddHandler(
                    HTTPPath.Parse("/api/v1/tickets/status"),
                    request => Task.FromResult(Answer(request, HTTPContentType.Application.OCTETSTREAM, emsp.Status)),
                    HTTPMethod.GET
                );

                await server.Start();

                return emsp;

            }

            private static HTTPResponse Answer(HTTPRequest Request, HTTPContentType ContentType, Byte[] Content)

                => new HTTPResponse.Builder(Request) {
                       HTTPStatusCode  = HTTPStatusCode.OK,
                       ContentType     = ContentType,
                       Content         = Content,
                       Connection      = ConnectionType.Close
                   }.AsImmutable;

            private static HTTPResponse OCPI(HTTPRequest Request, JToken Data)

                => Answer(Request,
                          HTTPContentType.Application.JSON_UTF8,
                          Encoding.UTF8.GetBytes(new JObject(
                              new JProperty("data",            Data),
                              new JProperty("status_code",     1000),
                              new JProperty("status_message",  "OK"),
                              new JProperty("timestamp",       DateTimeOffset.UtcNow.ToString("o"))
                          ).ToString()));

            public async ValueTask DisposeAsync()
            {
                await server.Stop();
                port.Dispose();
            }

        }

        #endregion

    }

}
