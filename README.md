# Sockless Nexus

A self-hosted inventory of every device in a home lab: what it is, what it is connected to, and whether it is still there. Part of the Sockless suite, with [Sockless Gate](https://github.com/sockless-coding/sockless-gate) and [Sockless Port](https://github.com/sockless-coding/sockless-port).

- **Collects by itself** from pfSense, UniFi, Juniper EX switches and Proxmox VE, and from agents on Linux and Windows. Anything else you enter by hand or import as CSV.
- **One device, not five:** what several sources say about the same device is put together. When that isn't certain, it asks you.
- **Networks:** VLANs and ranges from your sources, with an address plan: used, reserved, DHCP, free, and conflicts.
- **Topology:** what is plugged in where, down to the port, with VLANs and power, from the internet down. And a map of networks and VLANs with what is in them.
- **What stops without it:** for every device, what goes off or loses the network with it, and in which order to shut down. A list of weak points shows which devices take the most with them.
- **Exposures:** what Sockless Gate publishes on the web, who gets in, and which container and device answers.
- **Racks and floor maps:** draw where everything is, and print labels with a QR code.
- **Changes on devices**, such as a DHCP reservation or a VLAN on a port: with a preview, a password, a check afterwards and a way back. Off until you allow it.
- **Software:** what is installed on Debian, Ubuntu, Proxmox and Windows, which updates are waiting, and what has a known vulnerability. Install, update and remove from Nexus, or let machines update at night. Off until you allow it.
- **Power:** shut down machines with an agent, and wake devices over the network. See all UPSs side by side, and let machines shut down when a battery runs low. Off until you allow it.
- **Backups of configurations** of pfSense and Juniper every day, encrypted, with what changed since the last one. Off until you allow it.
- **Virtualization:** virtual machines, containers, and the hosts and Proxmox clusters that they run on, apart from the physical devices.
- **Backups of machines:** what Proxmox Backup Server and Veeam have, how recent it is, which jobs fail, and which virtual machines have no backup at all.
- **History and alerts** by webhook or email, for example for a device that nobody knows.
- **Reports:** what happened and what needs attention now, risks, your lab on paper, and what went on during an incident. To print or save as PDF, also on a schedule.
- **A language model, if you have one:** ask questions about your network in your own words, have a problem explained, and get a summary on top of a report. Optional, and your own server will do.
- **Roles and audit log:** Viewer, Operator and Admin, and a record of every change.

What you enter yourself is never overwritten, and a device never disappears because a source was unreachable.

**It has not been tried on real devices yet**, only against stand-ins made from the vendors' documentation. Let it read for a while before you allow changes. [docs/STATUS.md](docs/STATUS.md) lists what is not proven.

## Install

You need Docker with Compose.

1. Get this repository, and go to `deploy/`.
2. Copy `.env.example` to `.env` and fill in `DB_PASSWORD` and `NEXUS_SETUP_CODE`.
3. Run `docker compose up -d`. This downloads the newest release, or builds the code here when there is none. To always build it yourself, add `--build`.
4. Open <http://localhost:8090> on the same machine and create the first administrator with the setup code.

From other machines it only works over HTTPS, through a reverse proxy such as Sockless Gate: set `NEXUS_HOSTNAME`, and `NEXUS_ADDRESS` when the proxy runs on another machine.

**Keep it on the LAN and never expose it to the internet.** It holds the keys to your network. Turn on two-factor sign-in for every Admin, under your own name at the bottom of the menu.

## Add your devices

Under **Sources**, an Admin adds one source for each firewall, switch, controller or cluster. Make an account for Nexus only on each of them.

After saving, press **Test connection**. Nexus shows the fingerprint of the certificate or SSH key it met. Compare it with the one on the device before you accept it. After that, press **Turn on**.

### pfSense

It uses SSH, so no API package is needed.

1. Under **System > Advanced > Admin Access**, turn on SSH with *Public Key Only*. Allow it only from the address of Nexus, with a firewall rule.
2. Create a user for Nexus with the privilege *User - System: Shell account access*.
3. Install the package `sudo`, and let that user run `/usr/local/bin/php` as root without a password.
4. Add the source in Nexus. Its page then shows a public key: store it with the user on pfSense.

**This key can do anything on the firewall.** pfSense offers nothing narrower for what Nexus reads.

### UniFi

1. In UniFi Network on the console, open **Settings > Control Plane > Integrations**. Some versions have it under another name.
2. Create an API key and enter it in Nexus. It has all rights of the admin that made it.
3. For UniFi switches: turn on SNMPv3 in the system settings of UniFi Network, with a user and password made for this, and enter both in Nexus. It then also shows what is on which port, and the VLANs of ports. Leave versions 1 and 2c off, and let Nexus reach the switches on UDP port 161.

### Juniper EX

1. Turn on NETCONF: `set system services netconf ssh`
2. Create a user that can only read: `set system login user nexus class read-only`
3. Add the source in Nexus, and store the public key from its page with that user.
4. Allow NETCONF (port 830) only from the address of Nexus.

A switch with old software may need **Allow old encryption**.

Nexus can't find out how long a version of Junos gets fixes. Look it up in the [dates of Juniper](https://support.juniper.net/support/eol/software/junos/), and enter it under **Support ends** when you edit the device. Nexus warns 90 days before. Every other device has that field too.

### Proxmox VE

1. Under **Datacenter > Permissions**, create a user such as `nexus@pve`, and an API token for it with privilege separation.
2. Give the user and the token the role `PVEAuditor` on `/`, with *Propagate*.
3. For the addresses inside virtual machines, also give a role with `VM.GuestAgent.Audit` (version 9) or `VM.Monitor` (version 8).

One source is enough for a whole cluster.

From version 9.2.31 on, Nexus also sees which updates are waiting on each host. Older versions only tell that to a token that may change the host, so don't give it that right: install an agent on the host instead.

### Servers and computers

Under **Agents**, press **Add agent**. It shows one command each for Linux, Windows and a container. The agent reports serial numbers, disks, addresses and, with `lldpd` on Linux, the switch port. When a UPS is connected to the machine, it reports that too, through NUT or Eaton UPS Companion, and tells at once when the power fails. It also reports installed software and waiting updates. It takes no commands, except which version of itself to install, and changes to software after you allow them. It can also scan its own network, after you choose that on its page.

A workstation that is off at night gives an alert the first few times. After it was away and came back on three different days, Nexus expects that, and only gives an alert when it stays away much longer than usual. Servers always give one. You can choose something else on the page of the agent.

Agents update themselves to the version of Nexus, within two hours after you update Nexus. They never run ahead of it. Each one gets the new version from GitHub, or through Nexus when it can't reach GitHub, and only installs it when its signature is right. If the new version doesn't keep running, the old one comes back, and the page of the agent says why. You can turn updates off there, per agent.

Two kinds need you: a container, where you use the new image, and an agent from before this was possible (2026.12.3 and older). For that one, download the new version to the machine and run it with `install` and nothing behind it, once.

### TP-Link Easy Smart

These switches have no SNMP, so Nexus reads their web page. That shows ports, VLANs and power, but not what is plugged in: the switch it hangs off can tell that.

**Their web page has no encryption.** Whoever can read traffic between Nexus and the switch gets its password, and there is only one account, which may do everything.

1. Give the switch a password that you use nowhere else, and keep it in a network that only Nexus and admins reach.
2. Add the source and tick **Send the password without encryption**. Until then, nothing is sent.
3. Set it to collect every 60 minutes or so. The switch lets in one person at a time, so a run may sign you out of its page.

### Sockless Gate and Sockless Port

Together they fill **Exposures**: every site that Gate publishes, who gets in, which container answers, and which device that is on. Both need a version with a list for programs, and both tokens can only read.

**Gate**
1. In Gate, an Admin adds a program under **Users > Programs**, and copies the token.
2. Add the source with the address of Gate's admin page, such as `gate.example.com`. Compare the fingerprint of its certificate before you accept it.

**Port**
1. Port has to answer over HTTPS, through a reverse proxy or with its own `Port__Https__Port`. Nexus doesn't send a token without it.
2. In Port, an administrator makes a token under **Settings > Programs**.
3. Add the source. Then open each container host under **Exposures** and choose which device it is. Until then, Nexus goes by its address, and for the engine next to Port itself it has none.

Containers don't become devices, because they are made again with every update. They are on the page of the device they run on. The exception is a container with its own address on your LAN (macvlan): that is a device, and stays the same one when Docker gives it another MAC address. This needs a Port that tells the MAC addresses. Nexus only follows what Gate publishes: ports that your router forwards by itself are not in the list.

### Other switches, over SNMP

1. Turn on SNMPv3 with a user that can only read, signed and encrypted (authPriv), with AES-128. Turn versions 1 and 2c off: Nexus doesn't use them.
2. Allow UDP port 161 only from the address of Nexus.
3. Add the source with that user and both passwords. Tick **Sign with SHA-256** if the switch is set to it.

### QNAP NAS

1. On the NAS, open **Control Panel > Network & File Services > SNMP**, enable the service and choose only **SNMP V3**.
2. Enter a user made for Nexus, with HMAC-SHA for authentication and with privacy. Use passwords that you use nowhere else.
3. Allow UDP port 161 only from the address of Nexus.
4. Add the source with that user and both passwords. If the NAS has no choice of AES for privacy, tick **Encrypt with DES**.

**DES can be broken** by someone who records the traffic. The passwords are not in it, but names, addresses, serial numbers and disks are. So keep the NAS and Nexus in a network that you trust.

Nexus shows the model, software, ports and disks, and how healthy the disks, RAID groups, volumes, fans and power supplies are. A failing one gives an alert, and so does a volume that is 90% full. What Nexus shows is what the NAS says about itself, so keep its own notifications on too.

### Server with IPMI (Redfish)

Servers with IPMI have a small computer of their own on the board, the BMC. It also answers when the server is off. Nexus reads it over Redfish, the successor of IPMI, which Supermicro and most other makers have.

1. On the management page of the server, add a user for Nexus that can only read. Supermicro calls that role **User**, others **ReadOnly**.
2. Add the source with the address of that page, not of the server itself, and compare the fingerprint of its certificate.
3. Does the server run Proxmox without an agent of Nexus? Then it is there twice, because Proxmox doesn't say which hardware it runs on. Open one of the two and choose **Merge**. Nexus remembers that. With an agent on it, Nexus sees by itself that the server and its agent are the same device.

Nexus shows the model, serial number, BIOS, memory, network ports and the address of the BMC, whether the server is on, and its fans, power supplies, temperatures, voltages and the disks that the BMC knows. One that is critical gives an alert, and so does a warning of a sensor that lasts for 20 minutes.

Some makers ask for a licence for a part of Redfish. What Nexus could not read is on the page of the source.

To let an Admin turn the server on or off, or reset it, from Nexus:

1. Give the user of Nexus the role **Operator** on the management page, and choose **Allow changes** on the source. To only read, leave both as they are.
2. Under **Topology > Protected paths**, enter where Nexus runs. Until then, Nexus can turn the server on, but not off.
3. On the page of the device, choose **Power**. The preview shows what stops with it.

**Turning off and resetting are immediate**, as when you hold the power button. Virtual machines on it are not shut down first. Nexus refuses both when it needs the server itself, for example because it runs there, or because the server is a Proxmox node that Nexus also reads. It never refuses to turn the server on for that reason.

**Whoever controls a BMC controls the server.** Keep it in a network that only you and Nexus reach, and install its updates.

### Computer with Intel AMT (vPro)

Many business computers with an Intel processor have AMT, which also answers when the computer is off. Nexus shows whether the computer is on, its model, serial number, BIOS and memory. An Admin can turn it on or off, or reset it.

1. Set AMT up in the firmware menu of the computer (MEBx). Its own page then answers on port 16993 with HTTPS, or on port 16992 without.
2. On that page, add a user for Nexus under **User Accounts**, with the right to see hardware information. Use a password that you use nowhere else.
3. Add the source with the address of the computer. Nexus uses HTTPS and port 16993.
4. **Only when it has no HTTPS:** put `http://` in front of the address and tick **Allow HTTP, without encryption**. Nexus sends nothing to an address without HTTPS before you do.
5. Does the computer run Proxmox without an agent of Nexus? Then **Merge** the two, as with Redfish.

**Without HTTPS**, the password itself is not sent, but whoever can record the traffic can try to guess it, see what Nexus reads, and change what it asks for. Only do this in a management network that nobody else reaches.

To turn it on or off from Nexus:

1. Give the user of Nexus the right to remote control as well, and choose **Allow changes** on the source. AMT has to be version 12 or newer.
2. Under **Topology > Protected paths**, enter where Nexus runs. Until then, Nexus can turn the computer on, but not off.
3. On the page of the device, choose **Power**. The preview shows what stops with it.

**Turning off and resetting are immediate**, as when you hold the power button. Virtual machines on it are not shut down first. Nexus refuses both when it needs the computer itself, for example because it runs there, or because the computer is a Proxmox node that Nexus also reads. It never refuses to turn the computer on for that reason.

### Home Assistant

Nexus shows how Home Assistant itself is doing: its version, updates that are waiting, the problems under **Repairs**, and the last automatic backup. Of what Home Assistant controls, it only lists the Matter devices that use Thread.

1. In Home Assistant, open **Settings > People > Users** and add a user for Nexus. Leave **Administrator** off.
2. Sign in as that user, open its profile, and under **Security** create a long-lived access token.
3. Add the source with that token. It needs HTTPS. Without a port, 443 is used.
4. The first time, it becomes a device of its own. Is it a virtual machine that Nexus knows already? Then open one of the two and choose **Merge**. Nexus remembers that.

**The token can do more than read.** Home Assistant has no read-only tokens, so whoever has it can also switch things on and off. Nexus stores it encrypted, and only reads with it until you allow more.

**To switch lights and plugs from Nexus**, with Home Assistant 2026.12 or newer:

1. As an Admin, open the source and choose **Allow changes**.
2. Under **Smart home > Switching**, choose what can be switched. Nexus recognises many devices by their address. For the others, choose the device yourself.
3. Does a plug power a server, a switch or something else that has to stay on? Mark it as important. Then only an Admin can switch it, after a preview. The same happens when you entered a power cable from such a device to the plug.

Operators and Admins then have **On** and **Off** buttons under **Smart home**. One press is enough, and the history shows who did it.

Add one source for each Home Assistant. Problems and waiting updates give an alert, which can be turned off by kind. An update that you skipped, or that installs itself, gives none.

### Zigbee and Thread

Two sources, which work together:

- **Zigbee2MQTT** knows the devices: what each one is, whether it is online, its battery and signal, when it was last heard, and whether an update is waiting.
- **SMLIGHT SLZB coordinators** know their radios: what each is used for (Zigbee, Thread), its firmware and temperature, and whether something is connected to it.

**Zigbee2MQTT**
1. Turn on its frontend, and give it a token (`auth_token`). Without one, everyone in your network can control your devices.
2. Turn on `availability`, or nobody knows which devices are offline. Set `last_seen` under `advanced` to `ISO_8601`, to see when each was last heard.
3. Add the source with the address of its web page and the token. Without HTTPS, tick **Send the token without encryption**. Until then, nothing is sent.

**SLZB coordinator**
1. Set a user and password on its web page. There is only one account, so Nexus gets the same one as you.
2. Add the source with them. Without HTTPS, tick **Send the password without encryption**.
3. The coordinator is now there twice: as the box, and as the "Zigbee coordinator" of Zigbee2MQTT. Open one of the two and choose **Merge**. Nexus remembers that, and then knows what stops when the box does.

**Both could do more than read.** Whoever has the token can control your devices, and whoever has the password can change the coordinator. Nexus only listens to Zigbee2MQTT. The one message it can send asks which device goes through which router, and only after somebody pressed the button for it. What your devices measure or switch comes along, and Nexus throws it away.

The devices are under **Zigbee and Thread**, and listed apart under **Devices**. Each can have a location, notes and a place on a floor map. One that is offline for half an hour, or whose battery is at 10% or less, gives an alert.

Which device goes through which router, only the routers know. Under **Zigbee and Thread > Who goes through whom**, an Operator can press **Question the network** to have each one asked. That takes some minutes, in which your devices may react slowly, so Nexus never does it by itself.

**Thread**
- The coordinator only passes on the traffic of Thread devices, and doesn't know them. Home Assistant does, when they use Matter. Add it as a source (see above), and they are under **Zigbee and Thread > Thread devices**. The user without administrator rights is enough.
- To learn which devices use Thread, Home Assistant sends each Matter device one question over the radio. Nexus has that done once for each, and again after Nexus restarted.
- One that is offline for half an hour gives an alert. Nexus doesn't know the battery of a Thread device.
- Leave the port of the border router add-on closed. Whoever reaches it can read the key of your Thread network, without a password.

### Smart meter

Shows how much power each phase gives now. It needs a gateway on the P1 port of the meter that passes on its messages over the network, such as the one of Smart Gateways, which calls that telnet.

1. In some countries, ask your grid operator to open the P1 port.
2. Add the source with the address of the gateway. The port is 23, unless you add another one, such as `192.0.2.30:2001`.
3. Collect every few minutes, because Nexus only keeps the last reading.

There is no password and no encryption, so keep the gateway in a network that you trust. Nexus only listens.

Say on which phase an outlet is when you add it to a floor map, and for what is wired without a plug under **Edit**. **Devices > Phases** then shows the power of each phase next to what is on it.

### Proxmox Backup Server

Nexus shows how recent the backups of each machine are, whether they were verified, which jobs fail, and how full the datastores are. It reads the list of backups, never what is in them, and can't start or delete one.

1. Create a user for Nexus, such as `nexus@pbs`, and an API token for it.
2. Under **Permissions**, give **both the user and the token** the role `Audit` on the path `/`, with propagate.
3. Add the source with the token ID and its secret. Without a port, 8007 is used.
4. Add Proxmox VE as a source too. Then Nexus knows which machine a backup is of, by its number, and lists the machines without one under **Backups**.

A large datastore on hard disks can take a while to list. Then let Nexus collect every hour or so instead of every 15 minutes.

### Veeam Backup & Replication

For version 12 or newer. There are two ways, and which one you need depends on your licence. Use only one of them, or everything is there twice.

| Licence | Way |
|---|---|
| Enterprise Plus, Veeam Universal License, rental | REST API |
| Standard, Enterprise | An agent of Nexus on the backup server |
| Community Edition | An agent. The REST API only has a part |

**Through the REST API** of the backup server itself, not of Enterprise Manager:

1. On the backup server, create a user for Nexus, and give it only the role **Veeam Backup Viewer** under **Users and Roles**.
2. With multi-factor authentication, make it a service account, because Nexus can't enter a code.
3. Add the source with that user and password. Without a port, 9419 is used.

**Through an agent**, which uses the PowerShell module of Veeam. This only works when Veeam runs on Windows:

1. Install the agent on the backup server. Veeam 13 also needs PowerShell 7 there.
2. Choose an account for reading, and give it the role **Veeam Backup Administrator** under **Users and Roles**. Veeam lets no smaller role use PowerShell. It can't use multi-factor authentication. The account also has to be allowed to log on as a batch job, which administrators of that machine are.
3. In PowerShell as administrator, run this with that account. Windows asks for its password:

   ```powershell
   & "$env:ProgramFiles\Sockless Nexus Agent\sockless-nexus-agent.exe" veeam --account SERVER\nexus
   ```

It then reads once, and says what it found. From then on, a task of Windows reads every half hour. That task always runs the same script, which only reads, and Nexus can't send it anything. The agent itself gets no new rights: it only sees the result. The password stays in Windows, and Nexus never gets it. When the password changes, run the command again. `veeam --remove` stops it.

Jobs for file shares, applications and tape are not read this way. Some jobs for other hypervisors may be missing, but not the backups they make.

Veeam only tells the name of what is in a backup, and a name is not enough to say which device it is. So Nexus lists its backups without a link to a device.

**Alerts** come for a job that fails, a backup that is damaged, a store that is offline or nearly full, and a machine whose newest backup is more than 8 days old. Under **Alerts** you can change that number, and turn off each kind.

### Everything else

Enter any other device by hand, with its ports, or import a list under **Devices**. Other sources still see what is connected.

## Allow changes

Nexus only reads until an Admin allows changes for a source, on its page. That takes a local account with two-factor sign-in.

To allow changes without two-factor sign-in, set `NEXUS_CHANGES_NEED_TWO_FACTOR=false` in `.env` and run `docker compose up -d`. This applies to devices, software and update rules. **Whoever has the password of an Admin can then change your network.** Nexus still asks for the password, and shows a preview of every change.

1. Let it read for a week or so first, and check that what it shows is right.
2. Under **Topology > Protected paths**, say which ports lead to Nexus, and to the computer you work on. Nexus then refuses to touch them.
3. Follow the steps on the page of the source. Proxmox needs a second token, and Juniper another login class.
4. Start with something harmless, such as the description of a port that nobody uses.

Every change shows a preview first and is checked afterwards. Nexus refuses versions it was not tested on: it changes pfSense 2.7.2, UniFi Network 10, Proxmox VE 9, and Junos 12.3 and 15.1.

### Software on servers and computers

Under **Software**, open a machine and press **Allow changes**. The agent needs a few minutes after its installation before that is possible, and one in a container can only report.

- The machine works out what will change, and Nexus shows it. Nothing happens before you confirm it. Nexus asks for your password then, unless you entered it in the last 30 minutes.
- To update several machines at once, choose them under **Software**, or choose a program under **Updates by program**. You see the previews of all of them on one page, can leave machines out, and confirm once.
- Under **Update rules**, you choose machines, days and hours. You confirm a rule once, and from then on it updates by itself. It never installs or removes other programs, and only restarts when you allow that.
- Programs come from the package sources that the machine already has, or from winget on Windows. Operators and Admins also see what one user installed for themselves, with the account, so tell the people who use your machines.
- On Windows, apps from the Microsoft Store and programs of one user are only updated when you choose them, never by a rule or with "all updates". The Store doesn't say beforehand which version it brings. Programs of one user can only be updated or removed while that user is signed in. Ask them to close the program first.
- Removing an app from the Store is for one user, and others keep theirs. **It also deletes what the app kept for that user, such as the worlds of a game.** Save those first.
- When apps on Windows don't update, press **Troubleshooting** on the page of the machine. It shows what Windows knows about it, such as a program that is installed twice, failed installations or a policy, and what to try. Nexus repairs nothing there. The machine looks every six hours, or when you press **Look again**.
- **There is no undo.** Have a backup or a snapshot.
- **Whoever takes over Nexus can change software on every machine with an agent**, also where you didn't allow it, because that is stored in Nexus.

Nexus compares versions with public lists of vulnerabilities. It downloads them once a day from Debian, Ubuntu, Microsoft, CISA and NVD, always as whole lists. They can see which systems you have, but not which software. The first time, NVD is some 250 MB. **Container images** shows what Sockless Port found when it scanned them, and **Advisories** has the news of CERT-EU and CERT-SE. To turn it off, set `NEXUS_VULNERABILITY_FEEDS=false` in `.env`. Applications on Windows are not compared.

**Devices without an agent** lists the updates that wait on Proxmox VE, Proxmox Backup Server, UniFi devices and pfSense, as their sources know them. For pfSense that is what it found itself when somebody last opened its dashboard, because making it look can change the firewall. Nexus only shows these and gives an alert for each device. You install them on the device itself.

Nexus also says when a newer release of Debian, Ubuntu, Proxmox VE or Proxmox Backup Server is available, and warns 90 days before the support of a release ends. The lists come from Debian, Ubuntu and endoflife.date, and are always read for all of them. Going to another release is up to you: Nexus only links to the guide.

### Shut down and wake

Once changes are allowed for a machine with an agent, its page under **Devices** has **Shut down**. For several at once, choose them under **Software**. Nexus refuses what it needs itself, and what is on the way to it.

**Wake** is on the page of every device with a network card that Nexus knows the MAC address of. Another machine in the same network sends the packet, so you need one there with an agent, where changes are allowed, that stays on. Turn on Wake-on-LAN in the device first, mostly in its firmware, and sometimes in its system too. Nothing answers such a packet, so Nexus can only say that it was sent.

### Shut down when the battery of a UPS runs low

Under **Devices** > **UPSs**, open **When it runs low** of a UPS. Choose the machines, and at how many minutes or percent they shut down. Then turn it on, with your password. Changes have to be allowed for each of those machines.

It can take 5 minutes before a machine hears of it, so leave time for that. What runs in another machine goes first, and the machine that the UPS is connected to goes last. They stay off until somebody turns them on.

Nexus needs power itself for this, and so does the network. It also never shuts down the machine that it runs on. So let NUT or the Eaton software shut down that one, and keep it on the others as a second line.

## Reports

Under **Reports**, choose a kind, and print the result or save it as PDF:

- **Status:** what happened in a period, and how things are now. An Admin can have one made every week or month under **Schedule**.
- **Risks:** what can be reached from the internet, known vulnerabilities, machines without a recent backup, support that ends, and devices that take others with them.
- **The lab on paper:** in which order to shut down, networks, addresses, racks and cables. Print it before you need it, because you need it when Nexus is down.
- **After an incident:** everything that happened in a few hours or days, in order, with what was changed just before.

Status and risks also say what became more or less since the last one. Reports are a map of your network, so keep them somewhere safe.

### With a language model

Optional. An Admin sets one up under **Language model**: a server with the API of OpenAI, Anthropic or Ollama. LLM Router, llama.cpp, vLLM and LM Studio speak that of OpenAI. Nexus asks the server which models it has, so you can choose one. Then, for Operators and Admins:

- **Ask Nexus** answers questions such as "What stops when I turn off this switch, and when were its machines last backed up?". It looks the answer up in what Nexus knows, and shows which pages it came from. Only you can see what you asked.
- **Explain this** tells what a problem, a failed change of software, an advisory or a changed configuration means, and what to check first.
- **Write a summary** puts a few lines on top of a report.

Good to know:

- **Nothing depends on it.** When the server is off or the model isn't loaded, its buttons say so and the rest works as always. Nexus never makes LLM Router or Ollama load a model. For a server that doesn't say what is loaded, such as a service on the internet, allow asking it anyway.
- **It can't change anything.** It can only look things up, and only what you may see yourself.
- **It gets names, addresses and problems of your devices**, never passwords. An Admin can have a changed configuration explained. Then it gets the changed lines, with what looks like a secret hidden. Nexus can't know every secret, so read them first. Turn off the logging of whole requests on the server, and give Nexus a key of its own.
- **It can be wrong.** Figures, tables and lists in reports always come from Nexus. For an answer that matters, open the pages below it.
- A small model chooses the wrong things to look up. One of some 35B answered all 20 questions of our trial correctly.
- Ollama cuts off long texts when its context is small. Give it at least 16,000 tokens (`OLLAMA_CONTEXT_LENGTH=16384`).

## On your phone

Nexus works on a phone, and can be installed as an app. Both parts below need HTTPS with a certificate that the phone trusts, and a name instead of an IP address.

- **Install it:** on Android, open Nexus in Chrome and choose **Install app** in its menu. On an iPhone, open it in Safari and choose **Share > Add to Home Screen**. Without a connection to Nexus, the app only says so. It keeps no pages on the phone.
- **Sign in with your fingerprint or face:** open your own name at the bottom of the menu, choose **Passkeys** and add one. Do that on the phone itself, or on any computer with a fingerprint reader, camera or PIN. It replaces your password and the code of two-factor sign-in, but not the password that Nexus asks for before some changes.

A passkey belongs to the name in the address. After changing that name, sign in with your password and add new ones.

## Back up, restore and update

In `deploy/`:

- `./backup.sh` saves everything in one file under `backups/`, while Nexus keeps running. It keeps the newest 14. Run it every night with cron, and copy the files to another machine.
- `./restore.sh backups/<file>` puts one back, on this server or a new one. It saves what is there now first.
- To update, make a backup, then run `docker compose pull` and `docker compose up -d`. To stay on one version, set `NEXUS_VERSION` in `.env`.

**A backup contains the passwords and keys to your devices.** Keep it where only you can read it.

## Sign-in through a provider

Optional. Users can sign in through an OpenID Connect provider such as Keycloak, Authentik, Authelia or Microsoft Entra ID. Local accounts keep working next to it.

1. At the provider, register an application with a client secret and the redirect address `https://<NEXUS_HOSTNAME>/signin-oidc`.
2. Let it send the user's groups in a claim named `groups`. If it uses another name, set `OIDC_ROLE_CLAIM`.
3. In `.env`, uncomment `COMPOSE_FILE` and the `OIDC_` lines and fill them in. You need at least one of the three groups.
4. If the provider's certificate comes from a CA of your own, put the CA certificate (PEM) in `secrets/ca/`.
5. Run `docker compose up -d`. The sign-in page now has a second button.

The provider decides the role, each time someone signs in. Sessions last at most 12 hours. To end access at once, turn the user off under **Users**. Changing devices always needs a local Admin account, because Nexus asks for the password again, and for two-factor sign-in unless you turned that off.

## Read the inventory from another program

Under **Users > Programs**, an Admin makes a token for each program. It can only read.

- `GET /api/v1/devices` gives all devices that are not retired
- `?ip=192.0.2.10` or `?mac=00:00:5e:00:53:01` gives those with that address. It can be more than one

`kind` is one that Nexus knows, such as `Switch` or `Light`. `type` is the name of a type that you added yourself, or empty

Send the token as `Authorization: Bearer <token>`.

## Develop

Needs the .NET 11 SDK and Docker.

- `run.bat` starts a database and the app at <http://localhost:5090>. The setup code is `development-setup-code`.
- `dotnet test` runs the tests against a throwaway PostgreSQL.
- New migration: `dotnet tool restore`, then in `src/Sockless.Nexus`: `dotnet ef migrations add <Name> -o Common/Migrations`

Licence: MIT.
