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
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.ChargingTickets;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.CSMS.Tests;
using cloud.charging.open.ChargingStation.Tests;

using TheCSMS        = cloud.charging.open.CSMS.CSMS;
using TheStation     = cloud.charging.open.ChargingStation.ChargingStation;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// The certificate of the station key from end to end: the real charging
    /// station, once the real CSMS accepted it, asks for the certificate of the
    /// key it signs its challenge to an app with - SignCertificate of the type
    /// ChargingTicketCertificate over OCPP 2.1, of the certificateType of the
    /// security extension over OCPP 1.6 -, the CSMS has the CPO's PKI sign it
    /// and sends it back, and the station's challenge then carries the chain
    /// to the CPO's root (white paper "Charging Tickets", section 10.5).
    /// </summary>
    [TestFixture, NonParallelizable]
    public class InteropChargingTicketCertificateTests
    {

        #region Data

        private const String  CSMSName     = "csms-01";
        private const String  StationName  = "cs001";
        private const String  ThePassword  = "what-the-station-signs-in-with-here";
        private const String  StationId    = "DE*GEF*S2";

        private String             directory  = "";
        private TheCSMS?           csms;
        private TheStation?        station;
        private EST?               est;

        private readonly ConcurrentQueue<String>  csmsSaid     = new ();
        private readonly ConcurrentQueue<String>  stationSaid  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task StartTheCSMSAndThePKI()
        {

            directory = TestCSMSs.TemporaryDirectory("interop-ticket-certificates");
            csmsSaid.   Clear();
            stationSaid.Clear();

            est = new EST();

            var configuration = new JObject(
                                    new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                                    new JProperty("ocpp", new JObject(new JProperty("nodeId", CSMSName))),
                                    new JProperty("webSocketServer", new JObject(
                                        new JProperty("enabled",               true),
                                        new JProperty("address",               "127.0.0.1"),
                                        new JProperty("port",                  TestPorts.Free().ToUInt16()),
                                        new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                        new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp1.6"))
                                    )),
                                    new JProperty("certificateSigning", new JObject(
                                        new JProperty("chargingTicketCertificate",  $"http://127.0.0.1:{est.Port}/.well-known/est/tickets")
                                    ))
                                );

            csms = await InteropHelpers.StartedCSMS(Path.Combine(directory, "csms"), configuration);

            csms.Log.OnLogged += entry => csmsSaid.Enqueue(entry.Message);

            Assert.That(csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationName), ThePassword, null, I18NString.Create("The charging station"), out var error),
                        Is.True, error);

        }

        [TearDown]
        public async Task StopThemAll()
        {

            if (station is not null)
                try { await station.DisposeAsync(); } catch { }

            if (csms is not null)
                try { await csms.DisposeAsync(); } catch { }

            est?.Dispose();

            station = null;
            csms    = null;
            est     = null;

            TestCSMSs.Remove(directory);

        }

        #endregion

        #region (private) The station

        /// <summary>
        /// The station of DE*GEF with its station id and an EVSE of an id in the
        /// roaming networks - one that starts charges on tickets by itself -,
        /// dialling the CSMS with the given version of OCPP.
        /// </summary>
        private async Task AStationThatDials(String Version)
        {

            var stationDirectory  = Path.Combine(directory, "station");
            var stationConfig     = TestStations.Offline;

            stationConfig.Add(new JProperty("operator", new JObject(
                new JProperty("name",       "GraphDefined"),
                new JProperty("partyId",    "DE*GEF"),
                new JProperty("country",    "DE"),
                new JProperty("stationId",  StationId)
            )));

            stationConfig.Add(new JProperty("evses", new JArray(new JObject(
                new JProperty("id",                 1),
                new JProperty("connectors",         new JArray("sType2")),
                new JProperty("maxPower_kW",        22.0),
                new JProperty("operative",          true),
                new JProperty("physicalReference",  "A"),
                new JProperty("evseId",             "DE*GEF*E2*1")
            ))));

            var made = TestStations.New(stationDirectory, stationConfig);

            void Follow(TheStation one)
                => one.Log.OnLogged += entry => stationSaid.Enqueue(entry.Message);

            Follow(made);

            Assert.That(made.Connections.TryAddPasswordAuthentication(User_Id.Parse(StationName), ThePassword, I18NString.Create("CSMS login"), out var login, out var error),
                        Is.True, error);

            Assert.That(made.Connections.TryAddConnection(I18NString.Create($"The CSMS, {Version}"),
                                                          org.GraphDefined.Vanaheimr.Hermod.HTTP.URL.Parse($"ws://127.0.0.1:{csms!.OCPPServerSettings.TCPPort}/{StationName}"),
                                                          "CSMS", true, login, null,
                                                          out _, out error,
                                                          OCPPVersion: Version),
                        Is.True, error);

            station = await InteropHelpers.Booted(made, stationDirectory, Follow);

        }

        #endregion

        #region (private) Log / Until

        private String Log
            => $"{Environment.NewLine}The CSMS said: {String.Join(" | ", csmsSaid.TakeLast(25))}" +
               $"{Environment.NewLine}The station said: {String.Join(" | ", stationSaid.TakeLast(25))}" +
               $"{Environment.NewLine}The PKI was asked: {String.Join(", ", est?.Requests ?? [])}" +
               $"{Environment.NewLine}The station key: {station?.StationKeyJSON().ToString(Formatting.None)}";

        private Task Until(Func<Boolean> Condition, String What)
            => InteropHelpers.Until(Condition, What, () => Log, (Int32) TalkingToTheCSMSTests.Patience.TotalSeconds);

        #endregion


        #region TheStationKeyIsCertifiedByTheCPOsPKI(Version)

        /// <summary>
        /// Once the CSMS accepted it, the station asks for the certificate of
        /// its station key; the CSMS sends the CSR to the EST label of the
        /// charging ticket certificates, sends what comes back to the station
        /// with the type it was asked with, and notes it under the station id
        /// it names. The station's challenge then carries the chain, which
        /// leads to the CPO's root.
        /// </summary>
        [TestCase("OCPP2.1")]
        [TestCase("OCPP1.6")]
        public async Task TheStationKeyIsCertifiedByTheCPOsPKI(String Version)
        {

            await AStationThatDials(Version);

            await Until(() => station!.StationKey?.IsCertified == true, "The station key being certified");

            await Until(() => csms!.StationCertificates.Get(StationName, "ChargingTicketCertificate") is not null,
                        "The CSMS noting the charging ticket certificate the station took");

            var known  = csms!.StationCertificates.Get(StationName, "ChargingTicketCertificate")!;
            var nonce  = RandomNumberGenerator.GetBytes(StationChallenge.Length);

            Assert.That(station!.TryIssueStationChallenge(nonce, out var signed, out var error), Is.True, error);
            Assert.That(StationChallenge.TryParse(signed!.Bytes, out var challenge, out error),  Is.True, error);

            var root = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(est!.Root.RawData);

            Assert.Multiple(() => {
                Assert.That(est.Requests,                                         Has.Some.EqualTo("POST /.well-known/est/tickets/simpleenroll"), Log);
                Assert.That(known.CommonName,                                     Is.EqualTo(StationId));
                Assert.That(known.Source,                                         Is.EqualTo("signed"));
                Assert.That(csms.StationCertificates.Get(StationName, "ChargingStationCertificate"), Is.Null, "taken for the station's own certificate");
                Assert.That(challenge!.Station,                                   Is.EqualTo(StationId));
                Assert.That(challenge.Answers(nonce),                             Is.True);
                Assert.That(challenge.CertificateChain,                           Is.Not.Null, "the certified key sent no chain");
                Assert.That(challenge.IsSignedFor([ root ], out var signer, out var why), Is.True, why);
                Assert.That(Convert.ToHexString(SHA256.HashData(signer!.GetEncoded())),  Is.EqualTo(known.Fingerprint).IgnoreCase, "signed with another certificate than the CSMS knows");
            });

        }

        #endregion


        #region (private class) EST

        /// <summary>
        /// The EST server of the CPO's PKI, as much of it as the CSMS asks of
        /// it, on the loopback address: "simpleenroll" signs with the CPO's
        /// root, for digitalSignature, and "cacerts" hands out that root.
        /// </summary>
        private sealed class EST : IDisposable
        {

            private readonly TcpListener              listener;
            private readonly CancellationTokenSource  stop = new ();
            private readonly ECDsa                    rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            public X509Certificate2         Root      { get; }
            public UInt16                   Port      { get; }
            public ConcurrentQueue<String>  Requests  { get; } = new ();

            public EST()
            {

                var request = new CertificateRequest("CN=The CPO's root for its stations' keys", rootKey, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));

                Root     = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port     = (UInt16) ((IPEndPoint) listener.LocalEndpoint).Port;

                _        = Task.Run(Serve);

            }

            private async Task Serve()
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                    catch (Exception) { return; }
                    _ = Task.Run(() => Answer(client));
                }
            }

            private async Task Answer(TcpClient Client)
            {

                using var client  = Client;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));

                var stream = client.GetStream();
                var buffer = new Byte[4096];
                var raw    = new List<Byte>();
                var headEnd = -1;

                try
                {

                    while (headEnd < 0)
                    {
                        var read = await stream.ReadAsync(buffer, timeout.Token);
                        if (read == 0) return;
                        for (var i = 0; i < read; i++)
                            raw.Add(buffer[i]);

                        for (var i = Math.Max(0, raw.Count - read - 3); i <= raw.Count - 4; i++)
                        {
                            if (raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                            {
                                headEnd = i + 4;
                                break;
                            }
                        }
                    }

                    var headText = Encoding.ASCII.GetString(raw.GetRange(0, headEnd).ToArray());
                    var lines    = headText.Split("\r\n");
                    var request  = lines[0].Split(' ');
                    var headers  = lines.Skip(1).Where(line => line.Contains(':')).ToDictionary(line => line.Split(':', 2)[0].Trim().ToLowerInvariant(), line => line.Split(':', 2)[1].Trim());
                    var length   = headers.TryGetValue("content-length", out var len) ? Int32.Parse(len) : 0;
                    var body     = new Byte[length];
                    var already  = Math.Min(length, raw.Count - headEnd);

                    if (already > 0)
                        raw.CopyTo(headEnd, body, 0, already);

                    for (var read = already; read < body.Length;)
                    {
                        var chunk = await stream.ReadAsync(body.AsMemory(read), timeout.Token);
                        if (chunk == 0) return;
                        read += chunk;
                    }

                    Requests.Enqueue($"{request[0]} {request[1]}");

                    String status;
                    String answer;

                    if (request[0] == "POST" && request[1].EndsWith("/simpleenroll"))
                    {

                        var csr = CertificateRequest.LoadSigningRequest(Convert.FromBase64String(Encoding.ASCII.GetString(body)), HashAlgorithmName.SHA256);
                        csr.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));

                        using var certificate = csr.Create(Root.SubjectName,
                                                           X509SignatureGenerator.CreateForECDsa(rootKey),
                                                           DateTimeOffset.UtcNow.AddMinutes(-5),
                                                           DateTimeOffset.UtcNow.AddDays(200),
                                                           RandomNumberGenerator.GetBytes(16));

                        status = "200 OK";
                        answer = Convert.ToBase64String(new X509Certificate2Collection(certificate).Export(X509ContentType.Pkcs7)!);

                    }
                    else if (request[0] == "GET" && request[1].EndsWith("/cacerts"))
                    {
                        status = "200 OK";
                        answer = Convert.ToBase64String(new X509Certificate2Collection(Root).Export(X509ContentType.Pkcs7)!);
                    }
                    else
                    {
                        status = "404 Not Found";
                        answer = "no such thing";
                    }

                    var bytes = Encoding.ASCII.GetBytes(answer);

                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/pkcs7-mime; smime-type=certs-only\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
                    await stream.WriteAsync(bytes, timeout.Token);

                }
                catch (OperationCanceledException)
                { }

            }

            public void Dispose()
            {
                stop.Cancel();
                listener.Stop();
                stop.Dispose();
                Root.Dispose();
                rootKey.Dispose();
            }

        }

        #endregion

    }

}
