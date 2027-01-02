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

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.CSMS.Tests;
using cloud.charging.open.ChargingStation.Tests;
using cloud.charging.open.LocalController.Tests;

using TheCSMS        = cloud.charging.open.CSMS.CSMS;
using TheStation     = cloud.charging.open.ChargingStation.ChargingStation;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// Shared test utilities for the interop suites: polling with diagnostics,
    /// dual-stack TCP/UDP port allocation for HTTP/3 tests, and client
    /// certificate helpers.
    /// </summary>
    internal static class InteropHelpers
    {

        /// <summary>
        /// Wait until <paramref name="Condition"/> holds, or fail with the
        /// diagnostic <paramref name="Log"/> after <paramref name="Seconds"/>.
        /// </summary>
        public static async Task Until(Func<Boolean>  Condition,
                                       String         What,
                                       Func<String>   Log,
                                       Int32          Seconds  = 30,
                                       TimeSpan?      Every    = null)
        {

            var delay  = Every ?? TimeSpan.FromMilliseconds(50);
            var giveUp = DateTimeOffset.UtcNow.AddSeconds(Seconds);

            while (!Condition())
            {
                if (DateTimeOffset.UtcNow > giveUp)
                    Assert.Fail($"{What} did not happen within {Seconds} seconds.{Log()}");
                await Task.Delay(delay);
            }

        }

        /// <summary>
        /// A CSMS started, on other ports than those of its configuration where
        /// one of them is taken by the time it is bound - and on those alone
        /// where it is started again.
        /// </summary>
        /// <remarks>
        /// <see cref="TestPorts.StartedOnFreshPorts"/> asks for a new node at
        /// every attempt, and one made of the same configuration would ask for
        /// the same port: the configuration is given another one.
        /// </remarks>
        /// <param name="Directory">Its directory.</param>
        /// <param name="Configuration">Its configuration, which keeps the ports it was given in the end.</param>
        /// <param name="Again">Whether it is to come back on the ports it had, see <see cref="StartedAgain"/>.</param>
        public static Task<TheCSMS> StartedCSMS(String   Directory,
                                                JObject  Configuration,
                                                Boolean  Again = false)
        {

            var attempt = 0;

            return TestPorts.StartedOnFreshPorts(() => {

                       if (attempt++ > 0 && !Again)
                           foreach (var server in new[] { "webSocketServer", "webPayments" })
                               if (Configuration[server]?["port"] is not null)
                                   Configuration[server]!["port"] = TestPorts.Free().ToUInt16();

                       return TestCSMSs.New(Directory, Configuration);

                   });

        }

        /// <summary>
        /// A station started and booted as by <see cref="TestStations.Booted"/>,
        /// and followed whichever station that is.
        /// </summary>
        /// <remarks>
        /// Where one of its ports was taken, another station is made of its
        /// directory and started instead. A test that listens to the log of the
        /// first one alone never hears that the other was accepted.
        /// </remarks>
        /// <param name="Station">The station, not started, and followed already.</param>
        /// <param name="Directory">Its directory.</param>
        /// <param name="Follow">What a test does with a station it is to hear of: called for one made instead.</param>
        public static async Task<TheStation> Booted(TheStation          Station,
                                                    String              Directory,
                                                    Action<TheStation>  Follow)
        {

            var attempt = 0;

            var started = await TestPorts.StartedOnFreshPorts(() => {

                              if (attempt++ == 0)
                                  return Station;

                              var instead = TestStations.New(Directory);
                              Follow(instead);
                              return instead;

                          });

            // Not waited for, as TestStations.Booted does not either.
            _ = started.SendBootNotifications();

            return started;

        }

        /// <summary>
        /// A node started again, on the ports it had before: up to 90 seconds
        /// where one of them is taken.
        /// </summary>
        /// <remarks>
        /// No other port will do, as somebody dials that one. While the node was
        /// away the operating system may have given it to a connection somebody
        /// else opened: on Linux it is gone until a minute after that one has
        /// ended. A first start just takes another port, see
        /// <see cref="TestPorts.StartedOnFreshPorts"/>.
        /// </remarks>
        /// <param name="Start">What makes the node, on its ports, and starts it.</param>
        public static async Task<TNode> StartedAgain<TNode>(Func<Task<TNode>> Start)
        {

            for (var waiting = Stopwatch.StartNew(); ; )
            {
                try
                {
                    return await Start();
                }
                catch (PortUnavailableException) when (waiting.Elapsed < TimeSpan.FromSeconds(90))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }

        }

        /// <summary>
        /// Wait until an asynchronous <paramref name="Condition"/> holds, or
        /// fail with the diagnostic <paramref name="Log"/> after
        /// <paramref name="Seconds"/>.
        /// </summary>
        public static async Task UntilAsync(Func<Task<Boolean>>  Condition,
                                            Func<String>         What,
                                            Func<String>         Log,
                                            Int32                Seconds  = 30,
                                            TimeSpan?            Every    = null)
        {

            var delay  = Every ?? TimeSpan.FromMilliseconds(100);
            var giveUp = DateTimeOffset.UtcNow.AddSeconds(Seconds);

            while (!await Condition())
            {
                if (DateTimeOffset.UtcNow > giveUp)
                    Assert.Fail($"{What()} did not happen within {Seconds} seconds.{Log()}");
                await Task.Delay(delay);
            }

        }

        /// <summary>
        /// Find a loopback port that is free for TCP (IPv4) and UDP (IPv4 and
        /// IPv6) at the same time, as required by an HTTP/3-capable listener.
        /// </summary>
        public static UInt16 APortFreeForBoth()
        {

            for (var attempt = 0; attempt < 200; attempt++)
            {

                var port = Random.Shared.Next(20000, 32768);

                try
                {

                    using var udp4 = new UdpClient(new IPEndPoint(System.Net.IPAddress.Loopback,     port));
                    using var udp6 = new UdpClient(new IPEndPoint(System.Net.IPAddress.IPv6Loopback, port));

                    var tcp4 = new TcpListener(System.Net.IPAddress.Loopback, port);
                    tcp4.Start();
                    tcp4.Stop();

                    return (UInt16) port;

                }
                catch (SocketException)
                { }

            }

            throw new InvalidOperationException("No port free for TCP and UDP was found.");

        }

        /// <summary>
        /// Issue a P-256 client-authentication certificate signed by
        /// <paramref name="CA"/> and export it as PKCS#12, optionally with the
        /// CA's intermediate certificate included in the bag.
        /// </summary>
        public static Byte[] AnIdentity(TestCA   CA,
                                        String   Subject,
                                        Boolean  IncludeIntermediate  = true)
        {

            using var key     = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request       = new CertificateRequest($"CN={Subject}", key, HashAlgorithmName.SHA256);

            using var issued  = CA.Sign(request.CreateSigningRequestPem(),
                                        DateTimeOffset.UtcNow.AddDays(-1),
                                        DateTimeOffset.UtcNow.AddYears(1),
                                        ClientAuthentication: true);

            using var withKey = issued.CopyWithPrivateKey(key);

            var collection    = new X509Certificate2Collection { withKey };

            if (IncludeIntermediate && CA.Intermediate is not null)
                collection.Add(CA.Intermediate);

            return collection.Export(X509ContentType.Pkcs12)!;

        }

        /// <summary>
        /// Return the hex key pin of the leaf certificate (the one carrying
        /// the private key) inside a PKCS#12 <paramref name="Identity"/>.
        /// </summary>
        public static String KeyPinOf(Byte[] Identity)
        {

            var certificates = X509CertificateLoader.LoadPkcs12Collection(Identity, null);

            try
            {
                return KeyPin.FromCertificate(certificates.First(one => one.HasPrivateKey)).ToHex();
            }
            finally
            {
                foreach (var one in certificates)
                    one.Dispose();
            }

        }

    }

}
