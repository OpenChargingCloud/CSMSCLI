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

#region Usings

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.CommandLine;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.OCPP.SSH;

using cloud.charging.open.CSMS.CommandLine;

using CSMSNode = cloud.charging.open.CSMS.CSMS;

#endregion

namespace cloud.charging.open.CSMS.CLI
{

    /// <summary>
    /// One CSMS, with its web interface and a prompt, until 'quit', Ctrl+C or
    /// SIGTERM.
    /// </summary>
    /// <remarks>
    /// What every kind of node's program does is the node's: the switches and
    /// the words -h explains them with, why it could not be set up or could not
    /// start, what goes into the certificate store, the banner and the prompt.
    /// What is left here is the CSMS's: what its configuration holds, what of
    /// its certificate store it does not use yet, its charging station server's
    /// port, and what its banner says of OCPP and OCPI.
    /// </remarks>
    public class Program
    {

        #region (private static) Usage

        /// <summary>
        /// What -h shows: every node's switches, in a CSMS's words.
        /// </summary>
        private static readonly NodeUsage Usage = new (

            Program:            "CSMSCLI",
            Kind:               CSMSNode.CSMSKind,
            DefaultPort:        CSMSNode.DefaultHTTPPort,
            FrontendSources:    "libs/CSMS/CSMS/Frontend",

            ConfigurationSays:  "where the name servers, the time servers, the OCPP identification, the charging station " +
                               $"server, the web payment server, certificate signing and the OCPI identity of this CSMS live (default: {WWCPConfigFile.DefaultFileName} " +
                                "below the repository root). Without the file the CSMS runs on the system defaults; the " +
                                "Configuration pages of the web interface write it, and every change there takes effect at once.",

            CertificateKinds:   CSMSNode.CertificateKinds,

            CertificatesSays:   "v2gRoot, moRoot and oemRoot are kept, and used by nothing in this CSMS yet; tlsIdentity is " +
                                "presented on outbound connections and HTTPS; the charging station server's own certificate " +
                                "and the chains it accepts are not in this store, but on pages of their own."

        );

        #endregion

        #region (private static) WhatToDoAbout(Problem)

        /// <summary>
        /// What somebody can do about the ports set in the configuration file
        /// rather than with --port: the charging station server's and the web
        /// payment server's; null for the web interface's, which is every node's.
        /// </summary>
        private static String? WhatToDoAbout(PortUnavailableException Problem)

            => Problem.Whose == CSMSNode.StationServerPort

                   ? "Another copy of this CSMS already running is the usual answer. Stop it, or give the " +
                     "charging station server another port: \"port\" in the \"webSocketServer\" section of the configuration file."

                   : Problem.Whose == CSMSNode.WebPaymentServerPort

                         ? "Another copy of this CSMS already running is the usual answer. Stop it, or give the " +
                           "web payment server another port: \"port\" in the \"webPayments\" section of the configuration file."

                         : null;

        #endregion

        #region (private static) OverSSH(CSMS)

        /// <summary>
        /// Where the charging stations connect over SSH, as more lines of the
        /// station server's: the URL on a line of its own, then the subsystem
        /// and how many of them have a key - the host key they pin is the SSH
        /// server's, shown above. Nothing where OCPP over SSH is switched off.
        /// </summary>
        /// <remarks>
        /// The URL apart, as the partners' is: with the subsystem beside it,
        /// even "ssh://127.0.0.1:22351" made the line 93 columns wide - and
        /// the banner breaks no line of a kind's. So is the sentence for an
        /// SSH server that is off, which was 116.
        /// </remarks>
        private static String OverSSH(CSMSNode CSMS)
        {

            if (!CSMS.OCPPOverSSHServed)
                return "";

            if (CSMS.OCPPServerSSHURL is not String url)
                return "\nOCPP over SSH is switched on, but the SSH server is off:\nno charging station can connect over SSH";

            var withAKey = CSMS.WebSocketLogins.Logins.Count(login => login.Enabled && login.HasSSHKey);

            return $"\n{url}\nsubsystem {OCPPSshServer.OCPPSubsystem}, {withAKey} with an SSH key";

        }

        #endregion

        #region (private static) WebPayments(CSMS)

        /// <summary>
        /// Where the web payment page listens, beside the node's own interfaces,
        /// when switched on in the configuration file.
        /// </summary>
        private static IEnumerable<(String Label, String Value)> WebPayments(CSMSNode CSMS)
        {

            if (!CSMS.WebPaymentsEnabled || CSMS.WebPaymentURL is null)
                yield break;

            var line = $"{CSMS.WebPaymentURL}, {CSMS.WebPayments.StationsOrNone.Count} station(s)";

            if (CSMS.WebPayments.PublicBaseURL is not null)
                line += $"\nreached at {CSMS.WebPayments.PublicBaseURL}";

            yield return ("web payments", line);

        }

        #endregion


        public static async Task<Int32> Main(String[] Arguments)
        {

            Console.OutputEncoding = System.Text.Encoding.UTF8;

            #region Arguments

            // Every node's switches; a CSMS has none of its own.
            var arguments = NodeArguments.Parse(Arguments);

            // The charging stations' port is the configuration file's, which is
            // not there when the units are written: its default goes into the
            // .socket unit beside the web interface and SSH. It listens on every
            // address, --any or not, as the station server does.
            if (arguments.Refused(Usage,
                                  MoreListens: [ $"ListenStream={CSMSNode.DefaultStationServerPort}" ]) is Int32 refused)
                return refused;

            if (arguments.RefuseTheRest(Usage) is Int32 unknown)
                return unknown;

            var root = NodeProgram.RepositoryRoot("CSMSCLI.slnx");

            #endregion

            #region The CSMS

            CSMSNode csms;

            try
            {
                csms = new CSMSNode(
                           HTTPHostname:      arguments.HTTPHostname,
                           HTTPPort:          arguments.Port,
                           AccountsPath:      arguments.AccountsPathBelow(root),
                           ConfigFile:        new WWCPConfigFile(arguments.ConfigFilePathBelow(root)),
                           Frontend:          arguments.Frontend,
                           CertificatesPath:  arguments.CertificatesPath,
                           ConsoleLogLevel:   arguments.ConsoleLogLevel,
                           LogPath:           arguments.LogPathBelow(root),
                           BridgeDebugLog:    !arguments.NoTrace,
                           SSH:               arguments.SSH,
                           Web:               arguments.Web
                       );
            }
            catch (Exception e)
            {
                return NodeProgram.CouldNotBeSetUp(CSMSNode.CSMSKind, e, arguments.Verbose);
            }

            await using (csms)
            {

                if (csms.ImportCertificates(arguments, out _) is Int32 notImported)
                    return notImported;

                if (arguments.ListCertificates)
                    csms.ListCertificates();

                if (await csms.Started(arguments.Verbose, WhatToDoAbout) is Int32 notStarted)
                    return notStarted;

                #region What somebody who just started this needs to know

                foreach (var line in csms.Banner(
                                         BesideTheInterfaces: WebPayments(csms),
                                         OfTheKind: [
                                             ("OCPP node",      $"{csms.Node.Id} ({csms.Node.VendorName} {csms.Node.Model})"),
                                             ("stations",       csms.OCPPServerEnabled
                                                                    ? $"{csms.OCPPServerURL}{(csms.OCPPServerTLS ? "" : " (unencrypted)")}, " +
                                                                      $"{csms.WebSocketLogins.EnabledCount} login(s)" +
                                                                      OverSSH(csms)
                                                                    : "switched off - no charging station can connect"),
                                             ("OCPI operator",  $"{csms.PartyIdText} '{csms.BusinessDetails.Name}', " +
                                                                $"speaking {String.Join(", ", csms.OCPIVersions.Select(version => version.Label))}"),
                                             // The address and the counts on lines of their own: on one, a
                                             // five-digit port made it 82 columns wide.
                                             ("partners",       $"{csms.OCPIVersionsURL}\n" +
                                                                $"{csms.RemotePartyCount} partner(s), {csms.LocationCount} location(s)")
                                         ]))
                    Console.WriteLine(line);

                #endregion

                #region The command line, until 'quit', Ctrl+C or SIGTERM

                // The node's: a prompt where somebody can type, and waiting
                // where nobody can, with the log sharing the screen.
                await new CSMSCLI(csms).RunUntilStopped();

                #endregion

            }

            #endregion

            return 0;

        }

    }

}
