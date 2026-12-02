# Running the CSMS under systemd

How to install the CSMS as a systemd service on a Linux machine: published
once, started at boot, restarted when it crashes, stopped with the machine,
and spoken to over SSH and its web interface rather than at a console.

What the CSMS does when systemd starts it is what every node of WWCP_Node
does, and is explained under
[Running under systemd](../libs/WWCP_Node/README.md#running-under-systemd) in
WWCP_Node's README. In short:

- **No prompt at the console.** Its command line is served over SSH alone, on
  port 22351.
- **`Type=notify`.** `systemctl start` returns once the CSMS listens, not
  merely once the process exists, and `systemctl status` shows where it
  listens.
- **A log for the journal**, with a syslog priority on every line and no time
  or colour of its own.
- **Its files where systemd made room for them**: what it keeps in
  `/var/lib/csmscli`, its log files in `/var/log/csmscli`.

Tried on Debian 13 with systemd 257, in a container: the unit, the start, SSH,
the journal, the web interface, HTTPS with a redirect from port 80, reloading,
socket activation of all three ports with the station port taken over, a port
somebody else holds, updating and removing. Not tried there: `LoadCredential=`,
which systemd does not carry out in that container.


## What you need

- A Linux machine with systemd, x64. Nothing of .NET needs to be installed
  there: the CSMS is published self-contained.
- Wherever you build it - on that machine, on Windows or on another Linux
  machine: the .NET 11 SDK, Node.js (the web interface is built by npm and
  embedded into the program) and a clone with its submodules, as in
  [Getting it](../README.md#getting-it).
- An SSH key of your own, to sign in to the CSMS's command line with.
- **The ports:**
  - 2351: the web interface.
  - 2352: the charging stations' OCPP port, and the EMSPs' OCPI over
    WebSockets beside it - `"port"` in the `webSocketServer` section of the
    configuration.
  - 22351: SSH - the command line, and OCPP and OCPI over SSH.

  Open in the firewall what is to be reached from elsewhere.


## 1. Publish

From the repository root, once per clone, fetch the ISO 15118 schemas. They
are ISO's, under a licence you accept yourself:

```
bash libs/WWCP_ISO15118/tools/download-schemas.sh
```

Then publish - on Windows as well, for Linux:

```
dotnet publish CSMSCLI --configuration Release --runtime linux-x64 --self-contained --output publish/csmscli
```

Copy `publish/csmscli` to the machine, as `/opt/csmscli`, and make the program
executable - a copy from Windows loses the bit:

```
sudo mkdir -p /opt/csmscli
sudo cp -r publish/csmscli/. /opt/csmscli/
sudo chmod +x /opt/csmscli/cloud.charging.open.CSMS
```

`/opt/csmscli` is only read. Under systemd nothing below it is written - the
configuration, the accounts, the certificates, the SSH host key and the log
files all go below `/var`.


## 2. Bring your SSH key

The CSMS lets in the key you give it at its first start, as `root`, its
system administrator:

```
sudo mkdir -p /etc/csmscli
sudo cp ~/.ssh/id_ed25519.pub /etc/csmscli/you.pub
```

Without a key of your own, one is made up at the first start, and its private
key has to be read from `/var/lib/csmscli/first-start.txt` - see step 5.


## 3. Write the unit

`--systemd-unit` writes the unit instead of starting the CSMS, and starts it
with the rest of the command line - whatever you would have typed to start the
CSMS yourself:

```
/opt/csmscli/cloud.charging.open.CSMS --systemd-unit --any --authorize-ssh-key root=/etc/csmscli/you.pub | sudo tee /etc/systemd/system/csmscli.service
```

What you might put on that command line:

| | |
|---|---|
| `--any` | the web interface and SSH on every address, not only on 127.0.0.1 - to reach the CSMS from another machine. Without it, only through an SSH tunnel or a proxy on the same machine. |
| `--port <number>` | the web interface elsewhere than 2351; SSH follows, 20000 above it |
| `--ssh-port <number>`, `--no-ssh` | SSH elsewhere, or not at all |
| `--https-cert`, `--https-key`, `--redirect-port` | HTTPS, see [HTTPS with certbot's certificate](#https-with-certbots-certificate) |

Any other switch of `--help` goes there as well. A port below 1024 gives the
unit the one capability to bind it, and nothing more. Paths on that command
line are paths on the machine the unit is for, and `--systemd-unit` looks at
no file of it, so they need not exist yet. Write the unit again whenever you
change the line.

[`deploy/csmscli.service`](../deploy/csmscli.service) is the unit as
`--systemd-unit` writes it with no other switch: loopback only, no key. Copied
to `/etc/systemd/system/` as it is, it works too.

The watchdog is in the unit, commented out: `# WatchdogSec=30s`. Without the
`#`, systemd kills and restarts a CSMS that has not said it is alive for 30
seconds.


## 4. Start it

```
sudo systemctl daemon-reload
sudo systemctl enable --now csmscli
systemctl status csmscli
```

`active (running)`, with a status line such as "CSMS on
http://127.0.0.1:2351/, command line on ssh://127.0.0.1:22351.", means it
listens. If it is `failed`, the reason is in the journal (step 6).


## 5. Sign in

Over SSH, with your key:

```
ssh -p 22351 root@127.0.0.1
```

From elsewhere, with `--any`, use the machine's name. The journal names the
fingerprint of the CSMS's SSH host key, to compare with what `ssh` asks the
first time:

```
journalctl -u csmscli | grep "host key"
```

`help` says what can be typed there; `quit` or Ctrl+D leaves, and the CSMS
keeps running. The command line is interactive only: `ssh ... help`, a
command on ssh's own command line, is refused.

In the browser, `http://127.0.0.1:2351/`. The web interface asks for a
password, and `root`'s was made up at the first start. It is not in the
journal, which the groups adm and systemd-journal can read for months: it is
in a file only root and the service can read. Read it once, then delete it:

```
sudo cat /var/lib/csmscli/first-start.txt
sudo rm /var/lib/csmscli/first-start.txt
```

A first start without `--authorize-ssh-key` puts a made-up private key in that
file too. Replace it with your own key - `sshKeys root add ...`, then
`sshKeys root remove ...`, over SSH.

**The charging stations.** Their server starts switched off: no port to a
network is opened before somebody says so. Switch it on, and give the stations
their logins, on the web interface under **Charging stations** and
**WebSocket logins**. That takes effect at once, without a restart.


## 6. Follow it

```
journalctl -u csmscli -f
journalctl -u csmscli -p warning
```

The second shows only warnings and errors, since every line carries its
priority. The CSMS's own log files, one per UTC day, are in
`/var/log/csmscli`.


## Where its files are

- **`/var/lib/csmscli`:** what the CSMS keeps - its configuration
  (`configuration.json`), the accounts, the certificates, the logins of the
  stations, its OCPI files and its SSH host key. This is what to back up. It
  survives restarts and updates of the program.
- **`/var/log/csmscli`:** its log files.
- **The journal:** everything it says while it runs.

The service runs as a user systemd makes up for it (`DynamicUser=yes`). That
user may write in those directories and nowhere else. With `DynamicUser=` they
are really `/var/lib/private/csmscli` and `/var/log/private/csmscli`, and
`/var/lib/csmscli` and `/var/log/csmscli` are links to them.


## HTTPS with certbot's certificate

The user of the service may not read `/etc/letsencrypt/live/`. Hand the
certificate and its key to the service with `LoadCredential=`, which systemd
copies for it at every start to `/run/credentials/csmscli.service/`.

Name those copies on the command line the unit is written with:

```
/opt/csmscli/cloud.charging.open.CSMS --systemd-unit --any --https-cert /run/credentials/csmscli.service/fullchain.pem --https-key /run/credentials/csmscli.service/privkey.pem --redirect-port 80 --authorize-ssh-key root=/etc/csmscli/you.pub | sudo tee /etc/systemd/system/csmscli.service
```

Port 80 is below 1024, so the unit gets the capability to bind it. Then add
the credentials in a drop-in, which stays when the unit is written again:

```
sudo systemctl edit csmscli
```

```
[Service]
LoadCredential=fullchain.pem:/etc/letsencrypt/live/csms.example.org/fullchain.pem
LoadCredential=privkey.pem:/etc/letsencrypt/live/csms.example.org/privkey.pem
Environment=HOME=/var/lib/csmscli
```

```
sudo systemctl daemon-reload
sudo systemctl restart csmscli
```

**`HOME=` is needed.** Without a home directory it may write to, .NET turns
every TLS handshake away under this unit - silently: the CSMS says which
certificate the web interface shows, and no browser gets through. The unit
does not set one yet.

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

```
sudo systemctl reload csmscli
```

reads again, without a restart, what the CSMS keeps in files and may change
while it runs: the certificate store, the connections, and the chains the
station port accepts for client certificates. It also opens the log file
anew, for logrotate. The configuration file is not reloaded: its ports and
addresses take a restart. What could not be read is said in the journal. The
rest is in WWCP_Node's README, [Reloading](../libs/WWCP_Node/README.md#reloading).


## Socket activation

With a `.socket` unit beside the service, systemd holds the ports itself and
hands them over when it starts the CSMS. A station or a browser that connects
during a restart waits instead of being refused, and the first one to connect
starts a CSMS that is not running:

```
/opt/csmscli/cloud.charging.open.CSMS --systemd-socket --any | sudo tee /etc/systemd/system/csmscli.socket
sudo systemctl daemon-reload
sudo systemctl enable --now csmscli.socket csmscli.service
```

Give `--systemd-socket` the same `--any`, `--port`, `--ssh-port` and
`--redirect-port` as the unit's command line. It writes those ports - the web
interface, SSH and the redirect, on `127.0.0.1` or with `--any` on every
address - and the charging stations' port 2352, on every address as the
station server listens. Where the `webSocketServer`
section of the configuration names another port for the stations, change
that `ListenStream=` line to it.

The journal says of each socket who took it: "The WebSocket server of OCPP
accepts on the socket systemd handed over: [::]:2352". A socket that no
listener takes is a warning - port 2352 while the charging station server is
switched off, say. More in
[Socket activation](../libs/WWCP_Node/README.md#socket-activation).


## Updating

Publish anew, and replace the program while the service is stopped:

```
sudo systemctl stop csmscli
sudo rm -rf /opt/csmscli
sudo mkdir -p /opt/csmscli
sudo cp -r publish/csmscli/. /opt/csmscli/
sudo chmod +x /opt/csmscli/cloud.charging.open.CSMS
sudo systemctl start csmscli
```

Everything the CSMS keeps stays where it is, in `/var/lib/csmscli` - its
accounts, its certificates, its configuration and its SSH host key, so that no
SSH client takes it for an impostor afterwards. Write the unit again only when
the command line changes, or when a new version's unit differs from
[`deploy/csmscli.service`](../deploy/csmscli.service). A drop-in made with
`systemctl edit` stays as well.


## Removing it

```
sudo systemctl disable --now csmscli.service csmscli.socket
sudo rm /etc/systemd/system/csmscli.service /etc/systemd/system/csmscli.socket
sudo rm -r /etc/systemd/system/csmscli.service.d
sudo systemctl daemon-reload
sudo rm -r /opt/csmscli /etc/csmscli
```

Without a `.socket` unit or a drop-in, leave out what is not there. What the
CSMS kept stays in `/var/lib/private/csmscli` and its log files in
`/var/log/private/csmscli`, as systemd leaves them, until you remove them
yourself - back them up first if the CSMS may come back: its keys and
accounts are in there.


## When something is wrong

`systemctl status csmscli` and `journalctl -u csmscli -n 50` say why.

| What you see | Why, and what to do |
|---|---|
| `status=1/FAILURE` straight after the start, and no restart | A command line or a configuration the CSMS refused, or a port somebody else holds: "The web interface could not be given port 2351", say. Exit codes 1 and 2 are not restarted, as starting again would change nothing. Fix what the journal names, then `systemctl restart csmscli`. |
| `--https-cert: there is no file '/run/credentials/csmscli.service/...'` | The drop-in with `LoadCredential=` is missing, or names a file that is not there. |
| HTTPS: the browser gets no answer, and the journal says nothing | `Environment=HOME=/var/lib/csmscli` is missing from the drop-in - see [HTTPS](#https-with-certbots-certificate). |
| `no listener of this CSMS is on port 2352` | The charging station server is switched off, or listens on another port than the `.socket` unit's `ListenStream=`. |
| `Read-only file system` naming a path below `/opt/csmscli` | Something tried to write next to the program. That is a bug - please report it. |
| `Watchdog timeout` | The CSMS did not say it was alive within `WatchdogSec=`. systemd kills it and starts it again. |

A crash is restarted after five seconds.
