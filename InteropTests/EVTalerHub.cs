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
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.OpenSsl;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.COSE;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.POI;

using POIStation = cloud.charging.open.protocols.WWCP.POI.ChargingStation;
using POIEVSE    = cloud.charging.open.protocols.WWCP.POI.EVSE;

namespace cloud.charging.open.Interop
{

    /// <summary>
    /// What the payment page of the CSMS talks to for EV Taler, on the test
    /// bench: a hub of WWCP POI that proves the station of the EVSE - its
    /// operator with its EV Taler merchant and its ad hoc tariff, its meter
    /// with the key it signs with -, and a GNU Taler merchant backend that
    /// takes orders and is paid by hand. After WWCP_POI3_Tests'
    /// EVTalerOffersTests and TestParties, whose test project is no library.
    /// </summary>
    internal sealed class EVTalerHub : IAsyncDisposable
    {

        #region Data

        public  const String  MerchantKey      = "ESMBKNR5CMZPAYH9AD0QNKCPYSJSE0EN5MH4FMPKN683R63HMD3G";
        public  const String  ExchangeKey      = "F80MFRG8HVH6R9CQ47KRFQSJP3T6DBJ4K1D9B703RJY3Z39TBMJ0";
        public  const String  ExchangeURL      = "https://exchange.example.eu/";
        public  const String  MerchantURL      = "https://taler.example/instances/csms/";
        public  const String  AccessToken      = "secret-token:interop";

        private static readonly ConcurrentDictionary<(POIPartyId, POIKeyKind), (ECPrivateKeyParameters Private, POIPublicKey Public)> keys = [];

        #endregion

        #region Properties

        public RoamingNetwork_Id           Id          { get; }
        public ChargingStationOperator_Id  OperatorId  { get; }
        public RoamingNetworkHistory       History     { get; }
        public HTTPServer                  Server      { get; }
        public POI_API                     API         { get; }
        public FakeMerchant                Merchant    { get; } = new ();

        /// <summary>
        /// Where the CSMS reads the proofs: the trust anchor of the network.
        /// </summary>
        public String TrustAnchor
            => TrustAnchorAt(URL.Parse($"http://127.0.0.1:{Server.TCPPort}/RNs/{Id}"));

        /// <summary>
        /// The trust anchor of the network with the given servers, asked in
        /// this order.
        /// </summary>
        public String TrustAnchorAt(params URL[] URLs)
            => new RoamingNetworkTrustAnchor(Id,
                                             URLs,
                                             [ Key(NetworkParty(Id), POIKeyKind.Identity).Public.Id ]).ToURL();

        /// <summary>
        /// The key the CSMS signs the settlements with: a signing key of the
        /// operator in the network.
        /// </summary>
        public ECPrivateKeyParameters SettlementKey
            => Key(OperatorParty(OperatorId), POIKeyKind.Signing).Private;

        #endregion

        #region Constructor(s)

        private EVTalerHub(RoamingNetwork_Id           Id,
                           ChargingStationOperator_Id  OperatorId,
                           RoamingNetworkHistory       History,
                           HTTPServer                  Server,
                           POI_API                     API)
        {
            this.Id          = Id;
            this.OperatorId  = OperatorId;
            this.History     = History;
            this.Server      = Server;
            this.API         = API;
        }

        #endregion


        #region (static) Start(OperatorId, Station, EVSE, MeterSerial, MeterKey, PerKWh)

        /// <summary>
        /// A hub proving one station with one EVSE of the given operator, its
        /// meter signing with the given key, sold at the given price a kWh.
        /// </summary>
        public static Task<EVTalerHub> Start(ChargingStationOperator_Id  OperatorId,
                                             ChargingStation_Id          Station,
                                             EVSE_Id                     EVSE,
                                             String                      MeterSerial,
                                             Byte[]                      MeterKey,
                                             Decimal                     PerKWh)
        {

            var id       = RoamingNetwork_Id.Parse("rn-interop");
            var created  = DateTimeOffset.UtcNow.AddDays(-1);
            var tariff   = ChargingTariff_Id.Parse($"{OperatorId}*T_ADHOC");
            var pool     = ChargingPool_Id.  Parse($"{OperatorId}*P1");

            var network  = new RoamingNetwork(
                               id,
                               Created:                   created,
                               ChargingStationOperators:  [
                                   new ChargingStationOperator(
                                       OperatorId,
                                       Created:          created,
                                       EVTaler:          new EVTalerMerchant(URL.Parse(MerchantURL),
                                                                             MerchantKey,
                                                                             [ new EVTalerExchange(ExchangeKey, URL.Parse(ExchangeURL), Currency.EUR, new ImmutableI18NString([ new I18NPair(Languages.en, "Example Exchange") ])) ]),
                                       ChargingTariffs:  [ new ChargingTariff(tariff,
                                                                              Currency.EUR,
                                                                              [ new ChargingTariffElement([ new ChargingPriceComponent(ChargingDimensionTypes.ENERGY, PerKWh, StepSize: 1) ]) ],
                                                                              TariffType:  ChargingTariffType.AD_HOC_PAYMENT,
                                                                              Created:     created) ],
                                       ChargingPools:    [ new ChargingPool(
                                                               pool,
                                                               PaymentOptions:       [ PaymentOptions.EVTaler ],
                                                               AuthenticationModes:  [ AuthenticationMode.SecureDynamicQRCode([ SecureDynamicQRCodeChannels.Display ]) ],
                                                               Created:              created,
                                                               ChargingStations:     [ new POIStation(
                                                                                           Station,
                                                                                           Created:  created,
                                                                                           EVSEs:    [ new POIEVSE(
                                                                                                           EVSE,
                                                                                                           ChargingTariffIds:  [ tariff ],
                                                                                                           EnergyMeter:        new EnergyMeter(EnergyMeter_Id.Parse("meter-1"),
                                                                                                                                               SerialNumber:  SerialNumber.Parse(MeterSerial),
                                                                                                                                               PublicKeys:    [ new MeasurementPublicKey(MeterKey) ],
                                                                                                                                               Created:       created),
                                                                                                           Created:            created
                                                                                                       ) ]
                                                                                       ) ]
                                                           ) ]
                                   )
                               ]
                           );

            network = WithKeyStatement(WithKeys(network));

            var now           = DateTimeOffset.UtcNow;
            var history       = RoamingNetworkHistory.Start(network);
            var signing       = Key(NetworkParty(id), POIKeyKind.Signing);

            history.AttestationSigners = [ new RoamingNetworkCommitSigner(signing.Private, signing.Public.Id, COSEAlgorithm.ES256, RoamingNetworkCommitSignatureRoles.RoamingNetworkOperator) ];

            if (!history.TryAttest(out _, out var attestError, now))
                throw new InvalidOperationException($"The head of the network was not attested: {attestError}");

            var server  = new HTTPServer(IPAddress: IPv4Address.Localhost, TCPPort: IPPort.Zero, AutoStart: true);
            var api     = new POI_API(server);

            api.AddRoamingNetworkHistory(history);

            return Task.FromResult(new EVTalerHub(id, OperatorId, history, server, api));

        }

        #endregion

        #region StatePrice(EVSE, PerKWh)

        /// <summary>
        /// The operator states a new price a kWh at the EVSE, valid until the
        /// next one.
        /// </summary>
        public void StatePrice(EVSE_Id  EVSE,
                               Decimal  PerKWh)
        {

            var key        = Key(OperatorParty(OperatorId), POIKeyKind.Signing);
            var signer     = new RoamingNetworkCommitSigner(key.Private, key.Public.Id, COSEAlgorithm.ES256, RoamingNetworkCommitSignatureRoles.ChargingStationOperator, OperatorId.ToString());
            var statement  = signer.StatePrices(Id,
                                                nameof(EVSE),
                                                EVSE.ToString(),
                                                new ChargingPrices([ new ChargingTariffPrices(ChargingTariff_Id.Parse($"{OperatorId}*T_ADHOC"),
                                                                                              [ new ChargingTariffElement([ new ChargingPriceComponent(ChargingDimensionTypes.ENERGY, PerKWh, StepSize: 1) ]) ]) ]),
                                                stated is null ? 0 : stated.Sequence + 1,
                                                stated?.Digest);

            History.TryAddPriceStatement(statement, out var error);

            if (error is not null)
                throw new InvalidOperationException($"The price was not taken: {error}");

            stated = statement;

        }

        private RoamingNetworkPriceStatement? stated;

        #endregion

        #region WriteSettlementKey(Path)

        /// <summary>
        /// The settlement key as the CSMS reads it: a PEM file.
        /// </summary>
        public void WriteSettlementKey(String Path)
        {

            var key     = SettlementKey;
            var pair    = new Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair(
                              new ECPublicKeyParameters(key.Parameters.G.Multiply(key.D).Normalize(), key.Parameters),
                              key
                          );

            using var writer = new StreamWriter(Path);
            new PemWriter(writer).WriteObject(pair);

        }

        #endregion


        #region (private static) Keys of the parties

        private static POIPartyId NetworkParty(RoamingNetwork_Id NetworkId)
            => new ("RoamingNetworkOperator", $"{NetworkId}-RNO");

        private static POIPartyId OperatorParty(ChargingStationOperator_Id OperatorId)
            => new (nameof(ChargingStationOperator), OperatorId.ToString());

        private static (ECPrivateKeyParameters Private, POIPublicKey Public) Key(POIPartyId  Party,
                                                                                 POIKeyKind  Kind)

            => keys.GetOrAdd((Party, Kind), static key => {
                   var curve       = key.Item2 == POIKeyKind.Signing ? COSECurve.P256 : COSECurve.P521;
                   var parameters  = curve.DomainParameters!;
                   var seed        = SHA512.HashData(Encoding.UTF8.GetBytes($"interop:{key.Item1.EntityType}:{key.Item1.EntityId}:{key.Item2}"));
                   var d           = new BigInteger(1, seed).Mod(parameters.N.Subtract(BigInteger.One)).Add(BigInteger.One);
                   var privateKey  = new ECPrivateKeyParameters(d, parameters);
                   return (privateKey, new POIPublicKey(COSEKey.From(privateKey)));
               });

        private static JObject WithKeys(JObject     JSON,
                                        POIPartyId  Party)
        {

            JSON[POIPartyKeys.IdentityKeysProperty] = new JArray(Key(Party, POIKeyKind.Identity).Public.ToJSON(Embedded: true));

            // The signing keys of the roaming network operator are those of its certificates.
            if (Party.EntityType == "RoamingNetworkOperator")
            {
                JSON.Remove(POIPartyKeys.SigningKeysProperty);
                JSON[RoamingNetworkSigningKeyCertificate.JSONProperty] = new JArray(RoamingNetworkSigningKeyCertificate.Create(Key(Party, POIKeyKind.Identity).Private,
                                                                                                                               COSEAlgorithm.ES512,
                                                                                                                               RoamingNetworkOperator_Id.Parse(Party.EntityId),
                                                                                                                               Key(Party, POIKeyKind.Signing).Public,
                                                                                                                               DateTimeOffset.UtcNow.AddDays(-2)).ToJSON(Embedded: true));
            }
            else
                JSON[POIPartyKeys.SigningKeysProperty] = new JArray(Key(Party, POIKeyKind.Signing).Public.ToJSON(Embedded: true));

            return JSON;

        }

        private static RoamingNetwork WithKeys(RoamingNetwork Network)
        {

            var json = Network.ToJSON();

            json[RoamingNetwork.PropertyKeys.Operator] = WithKeys(json[RoamingNetwork.PropertyKeys.Operator] as JObject ?? new JObject(new JProperty("@id",         $"{Network.Id}-RNO"),
                                                                                                                                      new JProperty("created",     json["created"]),
                                                                                                                                      new JProperty("lastChange",  json["created"])),
                                                                 NetworkParty(Network.Id));

            foreach (var party in (json["chargingStationOperators"] as JArray ?? []).OfType<JObject>())
                WithKeys(party, new POIPartyId(nameof(ChargingStationOperator), party["@id"]!.Value<String>()!));

            if (!RoamingNetwork.TryParse(json, out var network, out var error))
                throw new ArgumentException("The roaming network with its keys is invalid: " + error);

            return network;

        }

        /// <summary>
        /// The network with the statement of the keys its proofs are trusted
        /// from - those of the trust anchor.
        /// </summary>
        private static RoamingNetwork WithKeyStatement(RoamingNetwork Network)
        {

            var identity      = Key(NetworkParty(Network.Id), POIKeyKind.Identity);
            var json          = Network.ToJSON();
            var keyStatement  = RoamingNetworkKeyStatement.Create(identity.Private,
                                                                  COSEAlgorithm.ES512,
                                                                  1,
                                                                  Network.Id,
                                                                  Network.Operator!.Id,
                                                                  [ identity.Public ],
                                                                  DateTimeOffset.UtcNow.AddDays(-2),
                                                                  DateTimeOffset.UtcNow.AddDays(30));

            json[RoamingNetwork.PropertyKeys.Operator]![RoamingNetworkKeyStatement.JSONProperty] = keyStatement.ToJSON(Embedded: true);

            if (!RoamingNetwork.TryParse(json, out var network, out var error))
                throw new ArgumentException("The roaming network with a key statement is invalid: " + error);

            return network;

        }

        #endregion


        #region (class) TwoServers

        /// <summary>
        /// The hub as two servers of its network: "first.example" and
        /// "second.example". Each can be out of reach, and the first one can
        /// stay behind: it then says what it said last, whatever came since.
        /// </summary>
        public sealed class TwoServers(EVTalerHub Hub) : HttpMessageHandler
        {

            private readonly HttpMessageInvoker                    network  = new (new SocketsHttpHandler());
            private readonly ConcurrentDictionary<String, String>  said     = new ();

            public URL      First         => URL.Parse($"http://first.example/RNs/{Hub.Id}");
            public URL      Second        => URL.Parse($"http://second.example/RNs/{Hub.Id}");

            public Boolean  FirstIsDown    { get; set; }
            public Boolean  FirstIsBehind  { get; set; }
            public Boolean  SecondIsDown   { get; set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage  Request,
                                                                         CancellationToken   CancellationToken)
            {

                var first = Request.RequestUri!.Host == "first.example";
                var path  = Request.RequestUri.PathAndQuery;

                if (first ? FirstIsDown : SecondIsDown)
                    throw new HttpRequestException("out of reach");

                if (!first || !FirstIsBehind)
                {

                    using var asked   = new HttpRequestMessage(Request.Method, $"http://127.0.0.1:{Hub.Server.TCPPort}{path}");
                    asked.Headers.Accept.ParseAdd("application/json");

                    using var answer  = await network.SendAsync(asked, CancellationToken);
                    var       text    = await answer.Content.ReadAsStringAsync(CancellationToken);

                    if (!answer.IsSuccessStatusCode)
                        return new HttpResponseMessage(answer.StatusCode);

                    if (!first)
                        return Said(text);

                    said[path] = text;

                }

                return Said(said[path]);

            }

            private static HttpResponseMessage Said(String Text)
                => new (HttpStatusCode.OK) { Content = new StringContent(Text, Encoding.UTF8, "application/json") };

            protected override void Dispose(Boolean Disposing)
            {
                if (Disposing)
                    network.Dispose();
                base.Dispose(Disposing);
            }

        }

        #endregion

        #region (class) FakeMerchant

        /// <summary>
        /// A GNU Taler merchant backend that takes orders and is paid by hand,
        /// as EVTalerOffersTests' is.
        /// </summary>
        public sealed class FakeMerchant : HttpMessageHandler
        {

            public sealed class Order(String OrderId, String Token, JObject ContractTerms)
            {
                public String                ID             { get; } = OrderId;
                public String                Token          { get; } = Token;
                public JObject               ContractTerms  { get; } = ContractTerms;
                public TaskCompletionSource  Paid           { get; } = new (TaskCreationOptions.RunContinuationsAsynchronously);
                public Decimal               Refunded       { get; set; }
            }

            public ConcurrentDictionary<String, Order>  Orders    { get; } = new ();
            public ConcurrentQueue<String>              Requests  { get; } = new ();

            public void Pay(String OrderId)
                => Orders[OrderId].Paid.TrySetResult();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage  Request,
                                                                         CancellationToken   CancellationToken)
            {

                var path = Request.RequestUri!.AbsolutePath;

                Requests.Enqueue($"{Request.Method} {Request.RequestUri.PathAndQuery}");

                if (Request.Headers.Authorization?.ToString() != "Bearer " + AccessToken)
                    return Answer(HttpStatusCode.Unauthorized, new JObject(new JProperty("code", 2), new JProperty("hint", "token")));

                const String prefix = "/instances/csms/private/orders";

                if (!path.StartsWith(prefix, StringComparison.Ordinal))
                    return Answer(HttpStatusCode.NotFound, new JObject(new JProperty("code", 3)));

                var rest = path[prefix.Length..].Trim('/');

                if (Request.Method == HttpMethod.Post && rest.Length == 0)
                {

                    var body      = JObject.Parse(await Request.Content!.ReadAsStringAsync(CancellationToken));
                    var order     = (JObject) body["order"]!;
                    var orderId   = order["order_id"]!.Value<String>()!;
                    var now       = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var payBy     = order["pay_deadline"]!["t_s"]!.Value<Int64>();
                    var delay     = body["refund_delay"]!["d_us"]!.Value<Int64>() / 1_000_000L;
                    var currency  = order["amount"]!.Value<String>()!.Split(':')[0];
                    var terms     = (JObject) order.DeepClone();

                    terms["timestamp"]               = new JObject(new JProperty("t_s", now));
                    terms["refund_deadline"]         = new JObject(new JProperty("t_s", payBy + delay));
                    terms["wire_transfer_deadline"]  = new JObject(new JProperty("t_s", payBy + delay + 86400));
                    terms["max_fee"]                 = $"{currency}:0.10";
                    terms["merchant_pub"]            = MerchantKey;
                    terms["merchant_base_url"]       = MerchantURL;
                    terms["merchant"]                = new JObject(new JProperty("name", "GraphDefined"));
                    terms["h_wire"]                  = "ABCD";
                    terms["wire_method"]             = "iban";
                    terms["exchanges"]               = new JArray(new JObject(new JProperty("url",        ExchangeURL),
                                                                              new JProperty("priority",   1024),
                                                                              new JProperty("master_pub", ExchangeKey)));

                    Orders[orderId] = new Order(orderId, "CLAIM" + orderId.Length, terms);

                    return Answer(HttpStatusCode.OK, new JObject(new JProperty("order_id", orderId),
                                                                 new JProperty("token",    Orders[orderId].Token)));

                }

                var parts = rest.Split('/');

                if (!Orders.TryGetValue(Uri.UnescapeDataString(parts[0]), out var known))
                    return Answer(HttpStatusCode.NotFound, new JObject(new JProperty("code", 2000)));

                if (Request.Method == HttpMethod.Get && parts.Length == 1)
                {

                    var query = System.Web.HttpUtility.ParseQueryString(Request.RequestUri.Query);

                    if (!known.Paid.Task.IsCompleted && Int64.TryParse(query["timeout_ms"], out var ms) && ms > 0)
                        await Task.WhenAny(known.Paid.Task, Task.Delay(TimeSpan.FromMilliseconds(Math.Min(ms, 5000)), CancellationToken));

                    if (known.Paid.Task.IsCompleted)
                    {

                        var terms = (JObject) known.ContractTerms.DeepClone();
                        terms["nonce"] = "NONCE";

                        return Answer(HttpStatusCode.OK, new JObject(new JProperty("order_status",   "paid"),
                                                                     new JProperty("refunded",       known.Refunded > 0),
                                                                     new JProperty("refund_pending", false),
                                                                     new JProperty("wired",          false),
                                                                     new JProperty("refund_amount",  $"EUR:{known.Refunded.ToString(CultureInfo.InvariantCulture)}"),
                                                                     new JProperty("contract_terms", terms)));

                    }

                    return Answer(HttpStatusCode.OK, new JObject(new JProperty("order_status",          "unpaid"),
                                                                 new JProperty("taler_pay_uri",         $"taler://pay/taler.example/instances/csms/{known.ID}/?c={known.Token}"),
                                                                 new JProperty("proto_contract_terms",  known.ContractTerms.DeepClone()),
                                                                 new JProperty("order_status_url",      $"{MerchantURL}orders/{known.ID}")));

                }

                if (Request.Method == HttpMethod.Post && parts.Length == 2 && parts[1] == "refund")
                {

                    if (!known.Paid.Task.IsCompleted)
                        return Answer(HttpStatusCode.Conflict, new JObject(new JProperty("code", 2201), new JProperty("hint", "unpaid")));

                    var body    = JObject.Parse(await Request.Content!.ReadAsStringAsync(CancellationToken));
                    var amount  = Decimal.Parse(body["refund"]!.Value<String>()!.Split(':')[1], CultureInfo.InvariantCulture);

                    known.Refunded = Math.Max(known.Refunded, amount);

                    return Answer(HttpStatusCode.OK, new JObject(new JProperty("taler_refund_uri", $"taler://refund/taler.example/instances/csms/{known.ID}/"),
                                                                 new JProperty("h_contract",       "HC")));

                }

                return Answer(HttpStatusCode.MethodNotAllowed, new JObject(new JProperty("code", 4)));

            }

            private static HttpResponseMessage Answer(HttpStatusCode  StatusCode,
                                                      JObject         JSON)

                => new (StatusCode) {
                       Content = new StringContent(JSON.ToString(), Encoding.UTF8, "application/json")
                   };

        }

        #endregion


        public async ValueTask DisposeAsync()
        {
            await API.   DisposeAsync();
            await Server.DisposeAsync();
            Merchant.Dispose();
        }

    }

}
