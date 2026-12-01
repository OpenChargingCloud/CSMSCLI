# Running the CSMS under systemd

This guide installs the CSMS on a Linux machine as a systemd service, in the
order the steps are done. What the node does differently when systemd starts
it is in the README of WWCP_Node,
[Running under systemd](../libs/WWCP_Node/README.md#running-under-systemd).
This page is about the CSMS.

Started by systemd, the CSMS has no prompt at the console. Its command line is
served over SSH alone, on port 22351. Bring your own SSH key to the first
start, as below, and you can type at it from the moment it runs.


## What it needs

- **To build it:** the .NET 11 SDK, Node.js (the web interface is built by
  npm and embedded into the binary) and a clone with its submodules, as in
  [Getting it](../README.md#getting-it). The machine you build on can be the
  Linux machine itself or any other one, since `--runtime linux-x64`
  publishes for Linux from Windows too.
- **To run it:** Linux with systemd, x64, and the .NET 11 runtime. If you
  publish with `--self-contained`, the runtime comes with the binary and
  nothing needs to be installed.
- **The ports:**
  - 2351: the web interface.
  - 2352: the charging stations' OCPP port, `"port"` in the
    `webSocketServer` section of the configuration.
  - 22351: SSH, the command line and OCPP over SSH.

  Open in the firewall what is to be reached from elsewhere.


## 1. Build and publish

On the build machine, once per clone, fetch the ISO 15118 schemas. They are
ISO's, under a licence you accept yourself:

```
bash libs/WWCP_ISO15118/tools/download-schemas.sh
```

Then publish into `/opt/csmscli`, or into a directory you copy there:

```
dotnet publish CSMSCLI --configuration Release --runtime linux-x64 --output /opt/csmscli
```

`/opt/csmscli` holds nothing but the program. The service never writes there,
and an update replaces it as a whole.


## 2. Bring your SSH key

Copy your public key to the machine, where the unit can name it:

```
mkdir -p /etc/csmscli
cp you.pub /etc/csmscli/
```

It is read at the first start and becomes the key of the account `root`. With
it, no password and no private key is made up that would have to be fetched
from the machine afterwards.


## 3. Write the unit

`--systemd-unit` writes the unit instead of starting the CSMS. The unit then
starts the CSMS with the rest of the command line, as given here:

```
/opt/csmscli/CSMSCLI --systemd-unit --any --authorize-ssh-key root=/etc/csmscli/you.pub > /etc/systemd/system/csmscli.service
systemctl daemon-reload
```

- **`--any`** lets the web interface and SSH listen on every address rather
  than the loopback alone. Without it they can be reached only from the
  machine itself, through an SSH tunnel or a proxy on the same machine.
- **[`deploy/csmscli.service`](../deploy/csmscli.service)** is the unit as
  `--systemd-unit` writes it with no other switch: loopback only, no key.
  Copied to `/etc/systemd/system/` as it is, it works too.
- **Any switch of `--help`** can go on that line: `--port`, `--ssh-port`,
  `--https`, `--redirect-port` and the others. A port below 1024 gives the
  unit the one capability to bind it, and nothing more. Change the line, write
  the unit again and run `systemctl daemon-reload`. A certificate from
  certbot also needs `LoadCredential=`, see
  [HTTPS with certbot's certificate](#https-with-certbots-certificate).


## 4. Start it

```
systemctl enable --now csmscli
systemctl status csmscli
journalctl -u csmscli -f
```

`systemctl status` shows the CSMS as `active (running)` once it listens,
because the unit is `Type=notify`. `journalctl -u csmscli -p warning` shows the
warnings alone.

Then sign in:

```
ssh -p 22351 root@127.0.0.1
```

From elsewhere, with `--any`, use the machine's name instead of `127.0.0.1`.
The banner in the journal prints the fingerprint of the CSMS's SSH host key,
to compare with what `ssh` asks the first time.

**The web interface's password.** The first start makes up a password for
`root` and keeps it out of the journal. It is in
`/var/lib/csmscli/first-start.txt`, readable by root alone: read it once with
`sudo cat`, then remove the file. A first start without `--authorize-ssh-key`
puts a made-up private key in that file too. Replace it with your own key
(`sshKeys root add ...`, then `sshKeys root remove ...` over SSH).


## Where its files are

- **`/var/lib/csmscli`:** what the CSMS keeps - its configuration, the
  accounts, the certificates, the logins of the stations and its SSH host key.
  This is what to back up. It survives restarts and updates of the binary.
- **`/var/log/csmscli`:** its log files, one per day.
- **The journal:** everything it says while it runs.

The service runs as a user systemd makes up for it (`DynamicUser=yes`). That
user may write in those directories and nowhere else. With `DynamicUser=` the
state directory is really `/var/lib/private/csmscli`, and `/var/lib/csmscli` is
a link to it.


## HTTPS with certbot's certificate

The user of the service may not read `/etc/letsencrypt/live/`. Hand the
certificate and its key to the service with `LoadCredential=`, which systemd
copies for it at every start to `/run/credentials/csmscli.service/`.

Name those copies on the command line the unit is written with.
`--systemd-unit` looks at no file of it, so they need not exist yet:

```
/opt/csmscli/CSMSCLI --systemd-unit --any --https-cert /run/credentials/csmscli.service/fullchain.pem --https-key /run/credentials/csmscli.service/privkey.pem --redirect-port 80 --authorize-ssh-key root=/etc/csmscli/you.pub > /etc/systemd/system/csmscli.service
```

Port 80 is below 1024, so the unit gets the capability to bind it. Then add
the credentials in a drop-in, which stays when the unit is written again:

```
systemctl edit csmscli
```

```
[Service]
LoadCredential=fullchain.pem:/etc/letsencrypt/live/csms.example.org/fullchain.pem
LoadCredential=privkey.pem:/etc/letsencrypt/live/csms.example.org/privkey.pem
```

```
systemctl daemon-reload
systemctl restart csmscli
```

The web interface now speaks HTTPS on 2351, and port 80 sends browsers there.
`--port 443` puts it on the usual port. `--https-cert` names the certificate
and its intermediates, certbot's `fullchain.pem`; `--https` alone would take
the certificate store's TLS identity instead, and the two do not go together.

Make `systemctl restart csmscli` certbot's deploy hook. systemd copies the
credentials at a start, so a renewed certificate takes a restart rather than
a reload.

Behind nginx or another proxy instead, keep the CSMS on the loopback (no
`--any`) and name the proxy as trusted in the `web` section, as in
[Building and running it](../README.md#building-and-running-it).

The charging stations' port is another listener. Its TLS certificate and the
chains it accepts are set on the web interface, not with these switches.


## Reloading

`systemctl reload csmscli` reads again, without a restart, what the CSMS keeps
in files and may change while it runs: the certificate store, the connections,
and the chains the station port accepts for client certificates. It also opens
the log file anew, for logrotate. The configuration file is not reloaded: its
ports and addresses take a restart. What could not be read is said in the
journal. The rest is in WWCP_Node's README,
[Reloading](../libs/WWCP_Node/README.md#reloading).


## Socket activation

With a `.socket` unit beside the service, systemd holds the ports itself and
hands them over when it starts the CSMS. A station or a browser that connects
during a restart waits instead of being refused:

```
/opt/csmscli/CSMSCLI --systemd-socket --any > /etc/systemd/system/csmscli.socket
systemctl daemon-reload
systemctl enable --now csmscli.socket csmscli.service
```

`--systemd-socket` writes the ports of the command line - the web interface,
SSH and the redirect, on `127.0.0.1` or with `--any` on every address - and
the charging stations' port 2352, on every address as the station server
listens. Where the `webSocketServer` section of the configuration names
another port for the stations, change that `ListenStream=` line to it. A
socket that no listener takes is said in the journal. More in
[Socket activation](../libs/WWCP_Node/README.md#socket-activation).


## Updating

Publish the new build over the old one and restart:

```
systemctl stop csmscli
dotnet publish CSMSCLI --configuration Release --runtime linux-x64 --output /opt/csmscli
systemctl start csmscli
```

What is in `/var/lib/csmscli` stays as it is. Write the unit again only when
the command line changes, or when a new version's unit differs from
[`deploy/csmscli.service`](../deploy/csmscli.service). A drop-in made with
`systemctl edit` stays as well.


## Removing it

```
systemctl disable --now csmscli.service csmscli.socket
rm /etc/systemd/system/csmscli.service /etc/systemd/system/csmscli.socket
rm -r /etc/systemd/system/csmscli.service.d
systemctl daemon-reload
rm -r /opt/csmscli /etc/csmscli
```

Without a `.socket` unit or a drop-in, leave out what is not there. What the
CSMS kept stays in `/var/lib/private/csmscli` and its log files in
`/var/log/private/csmscli`, until you remove them yourself - back them up
first if the CSMS may come back.


## When it does not start

`systemctl status csmscli` and `journalctl -u csmscli -n 50` say why. Exit
codes 1 and 2 are not restarted: a command line or a configuration the CSMS
refused, or a port that somebody else holds. Starting again would change none
of them. Fix what the journal names, then `systemctl restart csmscli`.

A crash is restarted after five seconds.
