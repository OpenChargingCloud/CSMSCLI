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

using System.Security.Cryptography.X509Certificates;
using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI;

using cloud.charging.open.protocols.OCPI;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

using cloud.charging.open.CSMS.OCPI;
using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.ChargingStation.Tests;

using TheCSMS        = cloud.charging.open.CSMS.CSMS;
using TheStation     = cloud.charging.open.ChargingStation.ChargingStation;
using V              = cloud.charging.open.protocols.OCPIv2_3_0;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// Another tariff while it charges, from end to end: the admin gives a
    /// charge paid for on the payment page another tariff, the real CSMS
    /// sends it to the real station with ChangeTransactionTariff, the station
    /// has its meter sign a reading at once and tells the CSMS, and the
    /// receipt bills each tariff from that signed reading on - no energy
    /// worked out, no billing error.
    /// </summary>
    public partial class InteropWebPaymentTests
    {

        #region (private) TheMeterOfEVSE1Signs(PKI, Meter)

        /// <summary>
        /// EVSE 1 of the station is metered by the given meter on the bench,
        /// read and written over Modbus/TLS as identities of the bench's PKI:
        /// it signs every session, and a reading where the price changes.
        /// </summary>
        private async Task TheMeterOfEVSE1Signs(String PKI, MeterOnTheBench Meter)
        {

            var readOnly    = AnIdentityOf(PKI, SunSpecRoles.ReadOnly);
            var gridService = AnIdentityOf(PKI, SunSpecRoles.GridService);

            Assert.That(station!.Certificates.Import(File.ReadAllBytes(Path.Combine(PKI, "ca.crt")), CertificateKind.TLSRoot, null, "meters' root",
                                                     [ TheStation.MeterCertificateUsage ], out _, out var error),
                        Is.True, error);

            var (success, failure, _) = await station.UpdateMeterConfiguration(new JObject(
                                                  new JProperty("evse",        1),
                                                  new JProperty("host",        "127.0.0.1"),
                                                  new JProperty("port",        Meter.Port.ToUInt16()),
                                                  new JProperty("identities",  new JObject(
                                                                                   new JProperty("read",   readOnly),
                                                                                   new JProperty("write",  gridService)
                                                                               )),
                                                  new JProperty("evseId",      "DE*GEF*E0001*1")
                                              ));

            Assert.That(success, Is.True, failure);

            await Until(() => (station.MetersStatusJSON()["meters"] as JArray)!.
                                  OfType<JObject>().
                                  FirstOrDefault(meter => meter.Value<Byte>("evse") == 1)?.
                                  Value<String>("state") == "reading",
                        "The station reading the meter of EVSE 1");

        }

        /// <summary>
        /// A client certificate of the bench's PKI, with its key and its chain,
        /// in the station's store as a TLS identity: its id there.
        /// </summary>
        private String AnIdentityOf(String PKI, String Role)
        {

            using var leaf  = X509Certificate2.CreateFromPemFile(Path.Combine(PKI, $"client-{Role}.crt"),
                                                                 Path.Combine(PKI, $"client-{Role}.key"));

            var chain = new X509Certificate2Collection();
            chain.ImportFromPemFile(Path.Combine(PKI, $"client-{Role}.chain.crt"));

            var bag = new X509Certificate2Collection { leaf };

            foreach (var certificate in chain)
                if (certificate.Thumbprint != leaf.Thumbprint)
                    bag.Add(certificate);

            Assert.That(station!.Certificates.Import(bag.Export(X509ContentType.Pkcs12)!, CertificateKind.TLSIdentity, null, $"meter {Role}", out var entry, out var error),
                        Is.True, error);

            return entry!.Id;

        }

        /// <summary>
        /// The thumbprints of the CAs the bench's PKI wrote: Windows keeps
        /// those a TLS context could not chain by itself, so they are let go of
        /// after the test (see TestStations.ForgetIssuingCAs).
        /// </summary>
        private static IEnumerable<String> AuthoritiesOf(String PKI)
        {

            foreach (var fileName in new[] { "ca.crt", "issuing-device-ca.crt", "issuing-clients-ca.crt" })
            {

                var path = Path.Combine(PKI, fileName);

                if (!File.Exists(path))
                    continue;

                using var authority = X509CertificateLoader.LoadCertificateFromFile(path);

                yield return authority.Thumbprint;

            }

        }

        #endregion

        #region (private) The admin

        /// <summary>
        /// The admin, signed in to the CSMS's web interface with the password
        /// it made up at its first start.
        /// </summary>
        private async Task<HttpClient> AdminSignedIn()
        {

            var admin    = new HttpClient { BaseAddress = new Uri(csms!.WebInterfaceURL.ToString()) };

            var response = await admin.PostAsync($"{TheCSMS.ExtAPIPath.ToString().TrimEnd('/')}/login",
                                                 new FormUrlEncodedContent([
                                                     new KeyValuePair<String, String>("login",     TheCSMS.DefaultAdminUser.ToString()),
                                                     new KeyValuePair<String, String>("password",  csms.GeneratedPassword!)
                                                 ]));

            Assert.That(response.IsSuccessStatusCode, Is.True, $"the admin could not sign in: {(Int32) response.StatusCode}");

            return admin;

        }

        /// <summary>
        /// The charge at EVSE 1, as the admin's page of the charges under way
        /// shows it.
        /// </summary>
        private static JObject? ChargeAtEVSE1(HttpClient Admin)

            => (Get(Admin, "api/v1/transactions").GetAwaiter().GetResult()["charges"] as JArray)?.
                   OfType<JObject>().
                   FirstOrDefault(charge => charge.Value<String>("station") == StationName &&
                                            charge.Value<Int32>("evseId")   == 1);

        #endregion


        #region AnotherTariffWhileItCharges_IsBilledFromTheReadingTheMeterSignedAtTheChange()

        /// <summary>
        /// Paid for at 49 cents a kWh, given 39 cents by the admin while it
        /// charges: the meter signs a reading at once (OCMF "T"), the CSMS
        /// takes the change from it, and the receipt bills what the meter
        /// counted before it at the one price and after it at the other.
        /// </summary>
        [Test]
        public async Task AnotherTariffWhileItCharges_IsBilledFromTheReadingTheMeterSignedAtTheChange()
        {

            var pki = TestStations.TemporaryDirectory("interop-meter-pki");

            try
            {

                await new ModbusPKI().BuildPKI(pki, "EnergyMeter01");

                // Signs 0 kWh at the start, as its register says, 2.5 kWh at a
                // change of the price, 12.5 kWh at the end.
                var signer = new SigningMeter { Counter = 0m };

                await using var meter = await MeterOnTheBench.Serving(pki, signer);

                await AStationThatDials("OCPP2.1");
                await TheMeterOfEVSE1Signs(pki, meter);

                var night = await csms!.OCPIVersions.OfType<OCPIv2_3_0>().Single().CommonAPI.AddTariff(
                                      new V.Tariff(
                                          csms.PartyId.CountryCode,
                                          csms.PartyId.PartyId,
                                          Tariff_Id.Parse("NIGHT"),
                                          Currency.EUR,
                                          [ new V.TariffElement(new V.PriceComponent(TariffDimension.ENERGY, 0.39m, 19m)) ],
                                          V.TaxIncluded.Yes,
                                          TariffType.AD_HOC_PAYMENT
                                      )
                                  );

                Assert.That(night.IsSuccess, Is.True, night.ErrorResponse);

                using var phone = Phone();

                var session         = await ScannedAndChecked(phone);
                var (key, payment)  = await Paid(phone, session);

                Assert.That((await Post(phone, $"api/psp/fake/{payment}", new JObject(new JProperty("decision", "accept")))).Value<Boolean>("ok"), Is.True);

                await StateOf(phone, session, "charging");

                await Until(() => station!.SignedSessions.All.FirstOrDefault(signed => signed.EVSE == 1)?.State == SignedSessionState.Running,
                            "The meter signing the session");

                // The admin gives it another tariff.
                using var admin = await AdminSignedIn();

                JObject? charge = null;

                await Until(() => (charge = ChargeAtEVSE1(admin))?.Value<Boolean>("canChange") == true,
                            $"The admin's page offering another tariff for the charge ({charge?.ToString(Formatting.None)})");

                var asked  = await admin.PostAsync($"api/v1/transactions/{StationName}/{charge!.Value<String>("transactionId")}/tariff",
                                                   new StringContent(new JObject(new JProperty("tariffId", "NIGHT")).ToString(), Encoding.UTF8, "application/json"));
                var answer = Parse(await asked.Content.ReadAsStringAsync());

                Assert.That(answer.Value<Boolean>("taken"), Is.True, $"{(Int32) asked.StatusCode} {answer.ToString(Formatting.None)}{Log}");

                // The station had its meter read at once and told the CSMS.
                await Until(() => (charge = ChargeAtEVSE1(admin))?["changes"]?.LastOrDefault()?["readAt"] is not null,
                            $"The CSMS told the reading at the change ({charge?.ToString(Formatting.None)})");

                Assert.Multiple(() => {
                    Assert.That(charge!.Value<String>("tariffId"),                       Is.EqualTo("NIGHT"));
                    Assert.That(signer.Changes,                                          Has.Count.EqualTo(1), "the meter did not sign a reading at the change");
                    Assert.That(signer.TariffChangeCommands.Any(command => command.At is null),
                                Is.True, "the meter was not told to read at once");
                });

                // The phone stops it; the meter signs the session as a whole.
                Assert.That((await Post(phone, $"api/sessions/{session}/stop", new JObject(new JProperty("key", key)))).Value<Boolean>("ok"), Is.True);

                await StateOf(phone, session, "ended", Seconds: 60);

                var receipt     = (JObject) (await Get(phone, $"api/sessions/{session}/receipt"))["receipt"]!;
                var settlement  = receipt["settlement"] as JObject;
                var energy      = (settlement?["lines"] as JArray ?? []).
                                      OfType<JObject>().
                                      Where (line => line.Value<String>("dimension") == "ENERGY").
                                      ToArray();

                var why         = $"{receipt.ToString(Formatting.None)}{Log}";

                Assert.Multiple(() => {

                    Assert.That(settlement?["billingErrors"] as JArray,                  Is.Empty, why);
                    Assert.That(energy,                                                  Has.Length.EqualTo(2), why);

                    // Before the change: 2.5 kWh at 49 cents, by the tariff it
                    // was paid for at.
                    Assert.That(energy.ElementAtOrDefault(0)?.Value<Int32?>("tariff") ?? 0,   Is.EqualTo(0),      why);
                    Assert.That(energy.ElementAtOrDefault(0)?.Value<Decimal>("quantity"),     Is.EqualTo(2.5m),   why);
                    Assert.That(energy.ElementAtOrDefault(0)?.Value<Decimal>("unitPrice"),    Is.EqualTo(0.49m),  why);
                    Assert.That(energy.ElementAtOrDefault(0)?.Value<Decimal>("gross"),        Is.EqualTo(1.23m),  why);

                    // After it: 10 kWh at 39 cents, by the tariff the admin gave.
                    Assert.That(energy.ElementAtOrDefault(1)?.Value<Int32?>("tariff"),        Is.EqualTo(1),      why);
                    Assert.That(energy.ElementAtOrDefault(1)?.Value<Decimal>("quantity"),     Is.EqualTo(10m),    why);
                    Assert.That(energy.ElementAtOrDefault(1)?.Value<Decimal>("unitPrice"),    Is.EqualTo(0.39m),  why);
                    Assert.That(energy.ElementAtOrDefault(1)?.Value<Decimal>("gross"),        Is.EqualTo(3.90m),  why);

                    Assert.That(settlement?.Value<Decimal>("gross"),                     Is.EqualTo(5.13m),  why);
                    Assert.That(receipt.Value<Decimal>("energyKWh"),                     Is.EqualTo(12.5m),  why);
                    Assert.That(receipt.Value<Decimal>("cost"),                          Is.EqualTo(5.13m),  why);

                    // The meter signed the tariff of each period, gross in
                    // cents, the bar between them (OCMF "TT").
                    Assert.That(station!.SignedSessions.All.FirstOrDefault(signed => signed.EVSE == 1)?.Document,
                                Does.Contain("\"TT\":\"001;EUR;0;49;0;0|001;EUR;0;39;0;0\""), why);

                });

                await Until(() => Provider().Get(payment)?.State == "captured", "The CSMS taking what the receipt says");

                TestContext.Out.WriteLine(why);

            }
            finally
            {
                TestStations.ForgetIssuingCAs(AuthoritiesOf(pki));
                TestStations.Remove(pki);
            }

        }

        #endregion

        #region AnotherTariffOverOCPP16_IsTheMessageOfItsOwn_TheReadingChecked()

        /// <summary>
        /// The same over OCPP 1.6, with the ChangeTransactionTariff of its own
        /// here: the station takes the tariff, its meter signs a reading at
        /// once, the admin's page shows it. The station was given its tariff at
        /// the start with the SetDefaultTariff of its own here, so the session
        /// began with a tariff text, and the reading at the change has one too.
        /// The signed value carries the public key of the meter as the OCA
        /// paper "Signed Meter Values in OCPP" has it - or, with
        /// PublicKeyWithSignedMeterValue Never, the CSMS asks the station for
        /// MeterPublicKey1 before it settles -, so the CSMS checks the reading
        /// at the change: each tariff prices its own energy, and there is no
        /// billing error.
        /// </summary>
        [TestCase("OncePerTransaction")]
        [TestCase("Never")]
        public async Task AnotherTariffOverOCPP16_IsTheMessageOfItsOwn_TheReadingChecked(String PublicKeyWith)
        {

            var pki = TestStations.TemporaryDirectory("interop-meter-pki");

            try
            {

                await new ModbusPKI().BuildPKI(pki, "EnergyMeter01");

                var signer = new SigningMeter { Counter = 0m };

                await using var meter = await MeterOnTheBench.Serving(pki, signer);

                await AStationThatDials("OCPP1.6");
                await TheMeterOfEVSE1Signs(pki, meter);

                Assert.That(station!.TryUpdateMeterValues(new JObject(new JProperty("publicKey", PublicKeyWith)), out var notUpdated, out _), Is.True, notUpdated);

                var night = await csms!.OCPIVersions.OfType<OCPIv2_3_0>().Single().CommonAPI.AddTariff(
                                      new V.Tariff(
                                          csms.PartyId.CountryCode,
                                          csms.PartyId.PartyId,
                                          Tariff_Id.Parse("NIGHT"),
                                          Currency.EUR,
                                          [ new V.TariffElement(new V.PriceComponent(TariffDimension.ENERGY, 0.39m, 19m)) ],
                                          V.TaxIncluded.Yes,
                                          TariffType.AD_HOC_PAYMENT
                                      )
                                  );

                Assert.That(night.IsSuccess, Is.True, night.ErrorResponse);

                using var phone = Phone();

                var session         = await ScannedAndChecked(phone);
                var (key, payment)  = await Paid(phone, session);

                Assert.That((await Post(phone, $"api/psp/fake/{payment}", new JObject(new JProperty("decision", "accept")))).Value<Boolean>("ok"), Is.True);

                await StateOf(phone, session, "charging");

                await Until(() => station!.SignedSessions.All.FirstOrDefault(signed => signed.EVSE == 1)?.State == SignedSessionState.Running,
                            "The meter signing the session");

                using var admin = await AdminSignedIn();

                JObject? charge = null;

                await Until(() => (charge = ChargeAtEVSE1(admin))?.Value<Boolean>("canChange") == true,
                            $"The admin's page offering another tariff for the charge ({charge?.ToString(Formatting.None)})");

                Assert.That(charge!.Value<String>("ocppVersion"), Is.EqualTo("1.6"));

                var asked  = await admin.PostAsync($"api/v1/transactions/{StationName}/{charge.Value<String>("transactionId")}/tariff",
                                                   new StringContent(new JObject(new JProperty("tariffId", "NIGHT")).ToString(), Encoding.UTF8, "application/json"));
                var answer = Parse(await asked.Content.ReadAsStringAsync());

                Assert.That(answer.Value<Boolean>("taken"), Is.True, $"{(Int32) asked.StatusCode} {answer.ToString(Formatting.None)}{Log}");

                // The station has its meter read at once - after it said yes.
                await Until(() => signer.Changes.Count == 1, "The meter signing a reading at the change");

                charge = ChargeAtEVSE1(admin);

                Assert.Multiple(() => {
                    Assert.That(charge!.Value<String>("tariffId"),                       Is.EqualTo("NIGHT"));
                    Assert.That(charge["changes"]?.LastOrDefault()?["accepted"],         Is.Not.Null);
                    Assert.That(signer.TariffChangeCommands.Single().At,                 Is.Null, "the meter was not told to read at once");
                    Assert.That(signer.TariffChangeCommands.Single().TariffText,         Is.EqualTo("001;EUR;0;39;0;0"));
                });

                Assert.That((await Post(phone, $"api/sessions/{session}/stop", new JObject(new JProperty("key", key)))).Value<Boolean>("ok"), Is.True);

                await StateOf(phone, session, "ended", Seconds: 60);

                var receipt     = (JObject) (await Get(phone, $"api/sessions/{session}/receipt"))["receipt"]!;
                var settlement  = receipt["settlement"] as JObject;
                var why         = $"{receipt.ToString(Formatting.None)}{Log}";

                var energy      = (settlement?["lines"] as JArray ?? []).Where(line => line.Value<String>("dimension") == "ENERGY").ToArray();

                Assert.Multiple(() => {

                    Assert.That(receipt["transparency"]?.Value<String>("verification"),  Is.EqualTo("ValidSignature"), why);
                    Assert.That(receipt["transparency"]?.Value<String>("publicKey"),     Is.EqualTo(SigningMeter.PublicKey).IgnoreCase, why);
                    Assert.That(settlement?["tariffs"]?.Count(),                         Is.EqualTo(2), why);
                    Assert.That(settlement?["billingErrors"] as JArray,                  Is.Empty, why);
                    Assert.That(energy,                                                  Has.Length.EqualTo(2), why);
                    Assert.That(energy.Sum(line => line.Value<Decimal>("quantity")),     Is.EqualTo(12.5m), why);
                    Assert.That(energy.ElementAtOrDefault(1)?.Value<Decimal>("unitPrice"), Is.EqualTo(0.39m), why);
                    Assert.That(receipt.Value<Decimal>("energyKWh"),                     Is.EqualTo(12.5m), why);

                    Assert.That(station!.SignedSessions.All.FirstOrDefault(signed => signed.EVSE == 1)?.Document,
                                Does.Contain("\"TX\":\"T\"").And.Contain("\"TT\":\"001;EUR;0;49;0;0|001;EUR;0;39;0;0\""), why);

                });

                TestContext.Out.WriteLine(why);

            }
            finally
            {
                TestStations.ForgetIssuingCAs(AuthoritiesOf(pki));
                TestStations.Remove(pki);
            }

        }

        #endregion

    }

}
