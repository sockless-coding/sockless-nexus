# Sockless Nexus: plan

Status: 2026-12-28. What is built is in [STATUS.md](STATUS.md).

Read [STATUS.md](STATUS.md) first when picking the work up. This file holds the design and the phases.

## Goal

One place that knows every device in the home lab: what it is, what it is connected to, where it stands, and whether it is still there. It fills itself from the systems that already know (firewalls, switches, access points, Proxmox) and from agents, and lets people add what no system knows, such as rack positions, rooms, serial numbers and notes. It can also change settings on those systems, one previewed and confirmed change at a time.

It is part of the suite with [Sockless Gate](https://github.com/sockless-coding/sockless-gate) (reverse proxy and firewall) and [Sockless Port](https://github.com/sockless-coding/sockless-port) (containers).

**Out of scope:** metrics and graphs over time (Prometheus, LibreNMS), log collection, container management (Port), routes and WAF (Gate), and several tenants.

## Decisions

### Given

- ASP.NET Core, C# 15, .NET 11, in vertical slices.
- Deployed as a Docker container, with agents that collect device information.
- The UI follows `sockless-guidelines`: Sockless theme, **Workshop** variant, **web app** surface.
- Sources: pfSense, UniFi, Proxmox, Juniper EX switches of the older generation, TP-Link Easy Smart switches, other switches over SNMP, QNAP NAS, servers with a BMC over Redfish, computers with Intel AMT, Home Assistant, Zigbee2MQTT, SMLIGHT SLZB coordinators and smart meters with a gateway on their P1 port.
- Where an agent can run, the agent collects. Everywhere else Nexus signs in to the device with a **dedicated Nexus account**, pfSense included.
- pfSense is reached over **SSH**. The unofficial REST API package is not installed.
- Nexus can **configure devices**, not only read them.
- OPNsense is considered: the design leaves room for it, and it has a phase of its own.
- Rack inventory and floor maps.

### Proposed

These are defaults, chosen so work can start. The [open questions](#open-questions) name the ones worth confirming first.

| Concern | Choice | Why |
|---|---|---|
| Structure | One web project with `Features/`, `Integrations/`, `Domain/`, `Common/`, plus a small agent project | Same as Gate, which already uses vertical slices |
| UI | Razor Pages rooted at `Features/`, htmx, plain CSS on the Workshop tokens | Same as Gate. Page and handler sit together in the slice, and no CSS build is needed |
| Database | PostgreSQL through EF Core | Same as Gate. Has native `inet`, `cidr` and `macaddr` types, and collectors write while people read |
| Sign-in | ASP.NET Core Identity, roles Viewer, Operator and Admin; OpenID Connect later | Same roles as Gate |
| Source of truth | The device. Nexus makes single changes when asked, and never enforces a wanted state | Changes made in a device's own UI stay valid, and Nexus can't undo them behind someone's back |
| Changes | A fixed list of typed changes per vendor. No command box, no scripts from the UI | Each can be checked, previewed, tested and undone |
| Who may change devices | Admin only at first, and off per source until an Admin turns it on | Reading is useful long before changing is trusted |
| SSH and NETCONF | SSH.NET, with a thin NETCONF client of our own if its built-in one falls short | One library for pfSense and Juniper |
| Agent direction | The agent calls Nexus over HTTPS, never the other way | Works across VLANs without opening ports on hosts. Nexus only needs reports, not a tunnel like Port's |
| Agent form | One Native AOT binary: a systemd service, a Windows service, or a container | In a container it sees little of the host's hardware, so the container form is mainly for scanning a network |
| Tests | xUnit v3 on Microsoft.Testing.Platform, with a throwaway PostgreSQL | Same as Gate |
| Releases | GitHub workflow, `year.month.revision`, images on ghcr.io | Same as the siblings |

## How it works

```
 pfSense ─┐ SSH
 UniFi   ─┤ API                 ┌──────────────── sockless-nexus ────────────────┐
 Omada   ─┼────────────────────▶│ Integrations ─▶ Snapshot ─▶ Reconcile ─▶ Devices│◀── browser
 Proxmox ─┘                     │                    ▲            │               │    (through Gate)
 Juniper ─── NETCONF ──────────▶│                    │            │               │
 switches, NAS ── SNMP ────────▶│                    │            └─▶ Events      │
 Gate, Port ── API ────────────▶│              agent reports        and alerts    │
                                └────────────────────▲───────────────│────────────┘
 agents (hosts, other VLANs) ───── HTTPS, outbound ──┘               ▼ PostgreSQL
```

1. A **source** (a collector or an agent) produces a **snapshot**: everything it can see now, in one shared vocabulary.
2. The snapshot is stored as that source's records. A source only ever writes its own records.
3. **Reconciliation** matches records to devices, using rules that are the same for every source.
4. The device page shows the merged result, and says which source each value came from.

Changes go the other way, through one path: see [Changing devices](#changing-devices).

### Rules that must not be broken

These go in `AGENTS.md` too.

1. **What a person entered is never overwritten by a source.** Discovered and entered values are stored apart. An entered value wins on display, and the discovered one stays visible next to it.
2. **A failed or partial collection never makes a device disappear.** Only a complete snapshot can say something is missing. An error, a timeout or an unread page of results means "unknown".
3. **Sources never delete devices.** A device not seen for a while becomes *Missing*. Only a person retires or deletes it.
4. **An IP address never identifies a device.** It is a property that changes.
5. **When matching is ambiguous, ask.** It goes to a review list. A wrong merge is much harder to undo than a duplicate.
6. **Collecting never changes anything.** Reading and changing are separate interfaces in the code. A collector can't reach the changing one.
7. **Secrets are encrypted, never shown again, never logged**, and only sent to the address they were entered for.
8. **TLS verification is never switched off.** Home lab devices have self-signed certificates: show the fingerprint on first connection, let an Admin accept it, and pin it. The same goes for SSH host keys. A changed certificate or key stops all contact and raises an alert.
9. **Every endpoint needs a signed-in user with a suitable role**, unless this document lists it as an exception. The server enforces it.
10. **A device is only changed through `Common/DeviceChange`**, after a person has seen the preview and confirmed it. Never from a schedule, a collector, reconciliation or an agent. There are two exceptions, each under a rule that an Admin confirmed: [updates of software](#phase-15-software), and [shutting down when the battery of a UPS runs low](#phase-24-ups).
11. **Values never become part of a command.** They are checked, then passed as data (standard input, XML or JSON), not put into a shell line or script text. The names of packages are checked too, and go to the package manager as arguments of their own, without a shell.
12. **Never change what isn't understood.** An unknown firmware version, or a setting that is no longer what the preview showed, stops the change.

### Changing devices

Every change follows the same steps, whatever the vendor:

1. **Ask.** A form in the slice makes a typed change, such as "reserve this address" or "put port 7 in VLAN 20".
2. **Check.** Is the version supported, is the source open for changes, and does it break a protection below?
3. **Preview.** Read the live state, and show what will differ and what is affected ("port 7: `nas-1` is connected").
4. **Confirm.** Names the device and the change. Risky ones ask for the password again, unless it was entered in the last 30 minutes.
5. **Read again.** If the live state differs from the preview, stop and show a new one.
6. **Save the old state**, then apply, one change at a time per device.
7. **Verify.** Connect anew, read back, compare. On failure, undo.
8. **Record** the change, the before and after without secrets, and the outcome in the audit log.

**Not cutting off the branch we sit on.** The worst mistake is a change that cuts Nexus, or you, off from the device:

- Nexus works out its own path to each device (management address, VLAN, uplinks) from the topology and marks it *protected*. An Admin can add to it, such as the port of their own PC. Changes to something protected are refused at first. When the topology isn't known, uplinks have to be marked by hand before changes can be turned on.
- Risky changes need an **undo that the device does by itself**, because Nexus may no longer reach it:

| Device | Undo by the device itself |
|---|---|
| Juniper | Built in: `commit confirmed` rolls back unless it is confirmed in time (10 minutes by default). Used for every change |
| pfSense | Not built in for this. Plan: before a risky change, start a timer on the firewall that puts the saved configuration back unless Nexus cancels it. To be proven on a test VM |
| OPNsense | Not found in the current API reference. Check, or use the same kind of timer |
| UniFi, Proxmox | Nothing known. Only changes that can't cut the path are offered |

- "Outcome unknown" is a result of its own. When the connection drops halfway, Nexus says so, reads again when it can, and never repeats the change by itself.

**What can be changed**, in the order it is worth building:

| Change | Where | Risk |
|---|---|---|
| Port description | Juniper | Low |
| DHCP reservation, DNS name for a host | pfSense, OPNsense | Low |
| Power-cycle a PoE port, restart an access point | UniFi | Low to medium |
| Start, stop, name and tag a VM | Proxmox | Medium |
| Turn a port on or off, VLANs of a port | Juniper | High |
| Install, update and remove software, install updates of the system, restart, shut down | Machines with an agent | High. No undo |
| Turn a light or plug on or off | Home Assistant | Low, or medium when something depends on it |
| Wake over the network (Wake-on-LAN) | Any device, through a machine with an agent in its network | Low |
| Turn a computer on or off, or reset it, without its system | Redfish, Intel AMT | High when it is on: the power goes at once. No undo |
| New VLAN across firewall and switches | All of them together | High. Several devices can't change as one, so this is a guided list of single changes. What has to be done by hand on the TP-Link is a step in it |

**Left out for now:** firewall rules, NAT, VPN and routing, firmware updates of network devices, and passwords on devices. The firewall's own UI does these better, and a mistake there is the most expensive.

### Identity: which records are the same device

This is the hardest part of the project, so it is built and tested before the second source arrives.

| Strength | Key | Note |
|---|---|---|
| Strong | Agent id, SMBIOS UUID, serial number with manufacturer | Ignore known filler values ("To Be Filled By O.E.M.", all zeros or all F) |
| Strong | The source's own id for the same object | Only within that source |
| Good | MAC address of a physical or VM interface | One device has several. Skip shared addresses such as VRRP/CARP (`00:00:5e:00:01:xx`) |
| Weak | Randomised MAC (locally administered bit set) | Phones. Never merges on its own. Listed apart, so they don't fill the inventory |
| Hint only | Hostname, IP address | Suggested in the review list, never merged on |

- Two devices with different strong keys never merge, even if they share a MAC.
- A person can merge, split and pin. Those decisions are stored and win over the rules from then on.
- Locally administered isn't always random: VMs and containers use such addresses too. When Proxmox or Port reports one, it counts as good.

### Data model

| Entity | Holds |
|---|---|
| `Device` | Name, kind (router, switch, access point, server, VM, container host, client, UPS, patch panel, other), status, entered fields (owner, purchase, warranty, notes, tags), optional parent (a VM on its host), and the phases of the mains that it is wired to |
| `DeviceType` | A kind that an Admin added: name, icon, and whether it belongs to the smart home |
| `SwitchLink` | Which light or switch of a Home Assistant is which device, and whether something depends on it |
| `Interface` | On a device: name, MAC, speed, type (physical, virtual, radio, management) |
| `Address` | IP on an interface or MAC, with network, how it was assigned (lease, reservation, static) and when last seen |
| `Network` | Prefix, VLAN id, name, gateway. The prefix is empty for a VLAN whose range nobody knows |
| `AddressRange` | Addresses in a network that are set apart: reserved by a person, or a DHCP pool. Often only one |
| `Link` | Interface to interface, with origin (LLDP, forwarding table, controller, entered) and confidence |
| `Source` | A configured connection: kind, address, encrypted secret, pinned certificate, interval |
| `SourceRecord` | What a source last said about one object: its id there, the normalised facts, first and last seen, the matched device |
| `CollectionRun` | Start, end, outcome (complete, partial, failed), counts, error |
| `Event` | Something seen to happen to a device: appeared, missing, moved port, new address, new firmware |
| `DeviceChange` | A change made by Nexus: who, what, preview, before and after, outcome (applied, undone, failed, unknown) |
| `AgentAbsence` | A time that an agent was silent for, and came back after. Kept for 60 days |
| `Machine`, `SoftwareItem` | The system of a machine with an agent, and what is installed on it, with the update that is waiting |
| `SoftwareJob` | One change of software: what was asked, the preview by the machine, who confirmed, outcome |
| `UpdateRule` | Which machines install updates by themselves, which updates and when |
| `KnownVulnerability`, `Finding`, `Rating` | What the public lists say, what of that is installed where, and how bad it is |
| `ImageScan` | What Sockless Port found in an image |
| `Advisory` | What a CERT published |
| `ConfigBackup` | A copy of the configuration of a device, compressed and encrypted |
| `ProtectedPath` | An interface, port or VLAN that changes must not touch, worked out or entered |
| `Location` | Tree: site → building → floor → room |
| `Rack`, `RackItem` | Height in U, numbering direction; an item has start U, height, face, depth, width, place from the left, what it stands on, and a device or a label ("shelf", "blank") |
| `FloorMap`, `MapPin`, `MapRoom` | Image and scale for a floor; a pin holds a device, rack or outlet at a position stored as a fraction of the image; a room is the outline of a location, stored the same way |
| `AuditEntry` | Who changed what |

A snapshot holds lists of facts: devices with their interfaces and addresses, networks, and later links. The outcome of matching is a C# 15 closed hierarchy (`SameDevice`, `NewDevice`, `Unclear`), so every outcome has to be handled or it doesn't compile.

### Solution layout

```
src/
  Sockless.Nexus/
    Features/            one folder per area, one slice per action
      Devices/  Networks/  Topology/  Racks/  FloorMaps/  Locations/
      Sources/           set up, test and run collectors; run history
      Reconciliation/    matching, review list, merge and split
      Agents/            enrolment, report endpoint, list
      Ports/  Reservations/  Power/     changes to devices, one slice per change
      Events/  Alerts/  Audit/  Users/  Auth/  Settings/
    Integrations/        PfSense/  OpnSense/  UniFi/  Junos/  Proxmox/  Gate/  Port/
    Domain/              entities and rules shared by slices
    Common/              database, options, layout, secrets, pinning, SSH, DeviceChange
  Sockless.Nexus.Agent/  Native AOT, no reference to the web project
  Sockless.Nexus.Protocol/  what the agent sends; AOT-compatible, no dependencies
tests/
  Sockless.Nexus.Tests/  Sockless.Nexus.Agent.Tests/
deploy/                  Dockerfile, Dockerfile.agent, compose.yaml, .env.example, backup and restore
dev/                     run script, fake vendor APIs, sample data
```

- Slices don't call each other. They share through the domain, the database or an explicit event.
- No `Services/`, `Repositories/` or `Managers/` layers. Code moves to `Common/` only when several slices need it.
- An integration turns a vendor's API into a snapshot and knows nothing about devices or the database. Adding a source is a folder in `Integrations/`, a settings form and fixtures.
- pfSense and OPNsense give the same facts and take the same typed changes. Pages ask what a source *can do*, never which vendor it is.

### Roles

| Action | Viewer | Operator | Admin |
|---|---|---|---|
| See devices, networks, racks and maps | yes | yes | yes |
| Edit devices, racks, maps and locations; merge and split | no | yes | yes |
| Run a collection now | no | yes | yes |
| Add, rename and delete types of devices | no | no | yes |
| Set up sources and their secrets, enrol agents | no | no | yes |
| Turn on backups of configurations, see and download them | no | no | yes |
| Change settings on a device | no | no | yes |
| See installed software and its vulnerabilities | no | yes | yes |
| Install, update and remove software, confirm update rules | no | no | yes |
| Switch lights and plugs that an Admin chose | no | yes | yes |
| Choose what can be switched, and switch what something depends on | no | no | yes |
| Shut down and wake devices | no | no | yes |
| Turn changes on for a source, edit protected paths | no | no | yes |
| Make and read reports, ask the language model | no | yes | yes |
| Have a changed configuration explained by it | no | no | yes |
| Schedule and delete reports, set up the language model | no | no | yes |
| Users, settings, alerts, audit log | no | no | yes |

Exceptions to sign-in: the sign-in pages, with a passkey too, first setup (with a one-time code), static files and what a browser needs to install Nexus as an app, `/health`, the agent endpoints, which check the agent's own credential, and `/api/v1`, which checks the read-only token of a program.

### Security

Nexus holds credentials that can **change** the firewall, the switches and the hypervisor, and a map of the whole network. Whoever takes over Nexus has the network. It needs at least the care given to the firewall itself.

- LAN only. In Gate, give it the LAN-only policy.
- Each device gets a dedicated Nexus account that nothing else uses, so its own log shows what Nexus did. Every device has a different key, token or password, so losing one doesn't open the others.
- That account starts with reading rights only, and gets more when changes are turned on for the device. The setup form says exactly which privileges to give, per vendor and step.
- Two-factor sign-in is required for anyone who changes devices. Whoever runs Nexus can turn that off with `NEXUS_CHANGES_NEED_TWO_FACTOR=false`, only in its environment and not in the UI. The local account, the password and the preview stay required.
- **Passkeys** sign in with the fingerprint, face or PIN of a device, in place of the password and the code. They are only for local accounts: for the others, the provider decides at every sign-in. Adding or removing one asks for the password every time. Signing in with one doesn't count as entering the password, and changing devices still needs two-factor sign-in turned on. A new password set by an Admin removes them.
- SSH uses keys, not passwords, where the device supports it. Nexus makes the key pair and shows only the public half.
- **pfSense is the exception to least access:** over SSH, reading the configuration and changing it most likely both need root, also with a dedicated account. See the notes under the sources.
- Data Protection keys live in a volume of their own. Backups need both that and the database.
- Agents: an enrolment token works once and for a short time. It is exchanged for a credential that is unique to the agent, stored hashed on the server, and can be revoked. What it reports is untrusted input, with size limits. It takes no commands, except which version of itself to install, and the typed orders for software below.
- **Software: whoever takes over Nexus can change software on every machine with an agent.** That was decided on purpose: an Admin allows it per machine in Nexus, not on the machine itself. So whoever controls Nexus or its database can allow it too. Only package sources that the machine already has can be used, but that is enough to do harm. The agent has no switch of its own against it yet.
- The lists of vulnerabilities are downloaded and compared here. Their servers learn which distributions and releases are in use, but not which software.
- **Backups of configurations hold the secrets of the device itself**, such as password hashes and VPN keys. So they are off until an Admin turns them on for a source, with the password. They are encrypted like other secrets, and shown with secrets hidden. Unlike a secret that somebody entered, they can be downloaded again, for a copy without them can't be put back. That is for Admins, asks for the password, and is in the audit log.
- Uploaded floor plans: PNG, JPEG and WebP only, decoded and written again on upload. No SVG, because it can carry script.
- Strict CSP (`'self'` only), as in the siblings.

## What each source gives

Checked on 2026-12-27 as far as noted. Check endpoint, command and field names against the documentation of the version in use when building each one.

| Source | How | Gives | Can be changed | Watch out for |
|---|---|---|---|---|
| **pfSense** | SSH, with scripts of our own sent over the connection | Interfaces, VLANs, gateways, DHCP pools, leases and reservations, ARP table | Reservations, DNS names | No stable interface: files and PHP functions can change with a version. Needs root |
| **OPNsense** | Its [official API](https://docs.opnsense.org/development/api.html), key and secret | The same | The same | Nothing to install. The path for Kea leases still has to be found |
| **UniFi** | Official local API, `/proxy/network/integration/v1`, header `X-API-KEY` | Sites, devices, ports, networks, clients | Port and device actions, networks | Names the **switch or access point** a client is on, **not the port** |
| **Juniper EX** (older generation) | NETCONF over SSH | Ports, VLANs, the devices behind its ports, LLDP, serial number | Port description, on or off, VLANs | Older models get no more fixes, and only know old SSH algorithms |
| **TP-Link Easy Smart** | Its web page, over HTTP | Ports, VLANs, power | Never | No encryption. Not what is behind a port: that only the switch it hangs off can say |
| **Other switches** | SNMPv3 | Ports, VLANs, the devices behind its ports, LLDP, serial number | Never | Only standard tables, and no power |
| **QNAP NAS** | SNMPv3 | Model, serial number, software, memory, ports, disks, and the health of disks, RAID groups, volumes, fans and power supplies | Never | QTS seems to encrypt SNMP only with DES. No serial numbers of disks |
| **Server with a BMC** | Redfish, over HTTPS | Model, serial number, system id, BIOS, memory, network ports, address and software of the BMC, whether it is on, and the health of fans, power supplies, sensors and disks | Turning it on or off, and resetting it | Some makers ask for a licence. Only the disks that the BMC knows |
| **Computer with Intel AMT** | WS-Management, over HTTPS, or HTTP when an Admin allows it for that source | Model, serial number, system id, BIOS, memory, version of AMT, and whether it is on | Turning it on or off, and resetting it | No fans or temperatures |
| **Home Assistant** | REST and WebSocket API with a token, over HTTPS | Version, waiting updates, problems it found, last automatic backup; Matter devices that use Thread, and whether they are online | Never | No other devices that it controls. Tokens can't be limited to reading, and it says no id of its own |
| **Zigbee2MQTT** | The WebSocket of its frontend, with its token | Zigbee devices with model, role, battery, signal, whether they are online, waiting updates; channel and version | Never | Often no encryption. The token can do everything, and what devices measure comes along |
| **SLZB coordinator** | Its pages for Home Assistant, `/ha_info` and `/ha_sensors` | Radios with their use, firmware and temperature; MAC, software | Never | Usually no encryption, and one account. Knows no Zigbee or Thread devices |
| **Smart meter** | The messages of its P1 port (DSMR), over a plain TCP connection to a gateway | Power now, in all and for each phase, with current and voltage; number of the meter | Never. Nothing is sent | No password and no encryption. Doesn't know the gateway. Encrypted messages, as in some countries, can't be read |
| **Proxmox VE** | REST API with an API token | Nodes, VMs, containers, their MACs and bridges; IPs through the guest agent | Start, stop, name, tags | IPs need the guest agent in the VM and more than `PVEAuditor` (`VM.GuestAgent.Audit` on PVE 9) |
| **Proxmox Backup Server** | REST API with an API token | Datastores, jobs, and per machine the newest backup, how many there are and whether they were verified | Never | Leaves out what the token may not see. Knows machines by their number in Proxmox VE only |
| **Veeam Backup & Replication** | REST API of the backup server, port 9419, with a user | Repositories, jobs, and per object the newest restore point | Never | Knows objects by name only. Its version is only for administrators. The licence decides whether the API may be used |
| **UniFi switches** | SNMPv3, as a part of the UniFi source | LLDP neighbours, forwarding table, VLANs of ports | Never | Optional. Small models have fewer tables, or no SNMP at all |
| **Agent** | HTTPS to Nexus | Hardware, serial numbers, disks, OS, interfaces; a UPS through NUT or Eaton UPS Companion; scan of its own network | Never. It takes no commands | See the agent phase |
| **Sockless Gate** | Its API, `/api/v1/hosts`, with a token | Sites, who gets in, and the backend of each | No | No devices. Only what Gate publishes, not what the router forwards |
| **Sockless Port** | Its API, `/api/inventory`, with a token | Container hosts and their containers, with ports and networks | No | No devices. Only over HTTPS. An endpoint that is offline makes the run partial |

### pfSense over SSH

- **Nothing of Nexus is installed.** It runs PHP scripts of its own on the firewall by sending them over standard input. They are part of Nexus, and the values travel separately as JSON.
- **Access:** a user `nexus` with the *Shell account access* privilege and an SSH key. That user isn't root, and Netgate says many files and commands are then out of reach. Netgate's own [`sudo` package](https://docs.netgate.com/pfsense/en/latest/packages/sudo.html) gives it the missing rights: run as root, without a password, limited to the one command Nexus needs (PHP).
- **That is still root.** Whoever can run PHP as root can do anything, so the limit guards against accidents, not against a stolen key. Try first what `nexus` can read without `sudo`: if ARP and leases work, only the configuration needs it.
- **On the firewall:** set SSH to *Public Key Only*, and allow it only from the address of Nexus. SSH is off by default.
- **Reading:** the configuration file holds VPN keys and password hashes. The script picks out the needed parts on the firewall and returns only those. The whole file only reaches Nexus when an Admin turns on backups for this firewall (phase 17). That is off by default.
- **Leases:** pfSense has two DHCP servers, ISC and Kea, with different lease files. A forum post names `/var/lib/kea/dhcp4.leases` for Kea. Both formats need fixtures.
- **Changing:** through pfSense's own PHP functions, never by editing the file, so that its configuration history gets an entry (30 are kept by default) and can put it back.
- **Versions:** reading works on unknown versions with a warning. Changing only works on versions the integration tests have run against.

### OPNsense

Its API is part of the product and documented: ARP, VLANs, and reservations for Kea and Dnsmasq. This is a more solid base than SSH. If you ever choose between the two firewalls again, it is an argument for OPNsense. Keys have the privileges of their user, so least access works here.

### Juniper EX, older generation

- NETCONF gives structured XML, so there is no screen output to parse. It also gives LLDP and the forwarding table, so SNMP isn't needed.
- **Confirmed commits work over NETCONF**, according to [Juniper's documentation](https://www.juniper.net/documentation/us/en/software/junos/netconf/topics/task/netconf-configuration-committing-with-confirmation.html): 600 seconds by default, and the old configuration comes back when time runs out or the session is ended. The switch announces the capability when connecting. Nexus checks that every time, and refuses to change anything without it.
- They don't work on a private copy of the configuration. So lock the shared one, and refuse to start when someone has changes that aren't committed yet. Otherwise Nexus would commit theirs too.
- Login class `read-only` for the Nexus account at first; a class of its own when changes are turned on.
- To check on the switch, by reading only: that its Junos version announces the capability, and which SSH algorithms it offers. SSH.NET lists old ones such as `diffie-hellman-group14-sha1` and `ssh-rsa`. Allow those per source, with a warning, never for all.
- This generation is expected to use Junos's older syntax for VLANs, different from newer EX switches. Build for the older one only.
- Models out of support get no more fixes, so keep the management address in a VLAN that only Nexus and admins reach.

**A switch is hard to emulate and usually in use, so:**

- Nothing automated ever runs against a real one. Tests use a fake NETCONF server that replays recorded sessions.
- Recording those sessions is reading only, and is done by a person.
- The first real changes are made by a person, from the UI: a description on an unused port, then turning an unused port off and on. Keep a console cable at hand and a saved copy of the configuration.

### TP-Link Easy Smart

These have a web page and a Windows utility, meant for people. No firmware note mentions SNMP, LLDP or HTTPS. So Nexus reads the web page, since the owner asked for it. That was not planned at first, because a new version of the software can break it.

- **It gives** ports, VLANs (802.1Q) and power over Ethernet. It has no forwarding table on its pages, so it never says which device is on which port.
- **No encryption:** the password goes over the network readable, and there is no certificate to compare. An Admin has to allow that per source. Until then, nothing is sent. The rule that TLS verification is never switched off still holds: this is only for something that has no TLS.
- **One account, and one person at a time.** Nexus gets the same rights as its owner, and reading may end the session of a person. It signs out after every run.
- **Only a fixed list of pages** is asked for, all of which only show something. Changes go through other addresses, which are not in the code.
- The password is only sent when the sign-in page of such a switch is there. Not when it has no password yet, because signing in would then set one, and not when the page wants it encrypted in the newer way.
- The names in the pages are not documented. They come from two MIT-licensed programs that read them, `hass_tplink_easy_smart` and `tplink-easysmart-mcp`.
- **The next switch helps:** if the TP-Link hangs off a switch that can be read, all devices behind it show up on that one port. Nexus can then say "behind `sw-poe`, port unknown", and a person fills in the port.
- That entered port is marked as entered, and gets a warning when the device is later seen somewhere else.

### Switches over SNMP

- For any switch without a source of its own. Only standard tables, so nothing in it is about a vendor. Which switch it is follows from its bridge address.
- Only SNMPv3, signed and encrypted, as with UniFi. SHA-1 or SHA-256, and AES-128. A switch that only has version 1 or 2c can't be read.
- An empty forwarding table makes the run partial: a switch that answers has at least seen who asks. It mostly means that the user may not read everything.
- Power over Ethernet is not read: the standard doesn't say which of its numbers is which port.

### QNAP

- From the tables of QNAP itself (NAS-MIB) and the standard ones. The names and forms come from that MIB and from a recording of a real NAS at the LibreNMS project. As with the switches, `dev/fake-unifi-switch` has made-up rows in the same form.
- SNMP was chosen because the web interface and SSH need an account that may do much more, and the agent has no systemd there.
- The documentation of QTS doesn't say how it encrypts SNMP. Another project that read a real one reports that it only offers DES. DES can be broken today, so it is a checkbox, off by default, like the old algorithms of Juniper. Both passwords are only used to make keys, and are never sent.
- Which NAS it is follows from its serial number. Without one, the run fails.
- Some of its tables may take seconds to make, and it answers one question at a time. So once it has answered, Nexus waits longer for each next try. An error says whether it never answered, refused the user, or stopped at a table.

### Servers with a BMC

- Redfish and not IPMI over the network: IPMI 2.0 gives a hash of the password to anyone who asks for it, and needs a library of its own. Redfish is JSON over HTTPS, with a certificate to pin.
- The names come from the schemas that DMTF publishes, not from one maker. Nexus follows the links in the answers, because the paths differ.
- Collecting only sends GET. Signing in with a session would create something on the BMC, so the password goes along with each request.
- A link counts only when it is a path below `/redfish/v1/`. Anything else could send the password elsewhere.

### Computers with Intel AMT

- WS-Management is SOAP with a digest of the password. The names and messages follow `go-wsman-messages` of Intel, which has recorded answers from AMT 12.
- HTTPS (port 16993) unless somebody writes `http://` and also ticks the box that allows it. Without the box, nothing is sent.
- The password is only ever sent as a digest, also over HTTPS.

### UniFi and Proxmox

- **UniFi:** in the published schema for Network 10.1.68, clients and device uplinks carry only a device id. The older, unofficial API does have the port, but needs a local account and can change without notice. For UniFi switches, Nexus asks the switches themselves over SNMP.
- **Proxmox:** a token with privilege separation needs roles of its own, so reading and changing get separate tokens. Containers (LXC) don't use the guest agent, so their addresses come from another call.

## Phases

Every phase ends with a working container and something useful on screen. The checkboxes are meant as one work session each; split one when it turns out bigger.

**Order:** the inventory comes before any source, so there is something to reconcile into. Reading comes before changing, because a safe change needs to know what is connected where. Racks need nothing from the sources, so Phase 8 can move forward if wanted.

### Phase 0: Foundations

- [x] Solution, build settings, `global.json`, PostgreSQL, first migration, test project, `run.bat` with a dev stack
- [x] Shell from the guideline (sidebar, top bar), tokens, fonts, htmx, CSP
- [x] First setup, sign-in with two-factor, roles, users, audit log
- [x] `Dockerfile`, `compose.yaml`, health check, CI with build and tests

Port the sign-in, layout and secret handling from Gate instead of designing them again.

**Done when:** `docker compose up` gives an empty, themed app that you can sign in to, and every page refuses a user without the right role.

**Status: done.** Notes:

- Sign-in, users, audit log, layout and styles come from Gate, without its external sign-in. Two-factor is each user's own choice for now; Phase 6 makes it a condition for changing devices.
- `SecretVault` was left out. Take it from Gate with the first source that has a secret.
- Capabilities (`Domain/Access.cs`) only list what exists. Each feature adds its own.
- The port is plain HTTP and only open on the server itself by default. The session cookie is always `Secure`, so other machines need a proxy with TLS.

### Phase 1: Inventory by hand

- [x] Devices: list with search and filters, create, edit, retire, delete
- [x] Interfaces, addresses, networks and VLANs
- [x] Locations, tags, and import and export as CSV

**Done when:** the lab could be documented by hand, without any source.

**Status: done.** Notes:

- Entered and discovered facts are two sets of columns on `Device`. A null `SourceId` on an interface, address or network means that a person entered it.
- An address belongs to a network because it is in its range. That isn't stored.
- Import only adds devices, all or none. It never updates existing ones.
- Search runs in memory and shows at most 500 devices.

### Phase 2: Collection and matching, with Proxmox

- [x] Snapshot facts, source records, runs, scheduling with backoff, and one run at a time per source
- [x] Source setup: secrets, certificate pinning, "Test connection" that says what is missing
- [x] Matching rules as pure functions, with a test for every row of the identity table
- [x] Proxmox: nodes, VMs, containers
- [x] Review list, merge and split; the device page shows where each value came from

**Done when:** VMs appear under their node, a renamed VM stays the same device, and stopping Proxmox during a run makes nothing go missing.

**Status: done, against a fake Proxmox.** It was written from Proxmox's published API description and never tried on a real one. Notes:

- Rules: `Domain/Matching.cs` (which device) and `Domain/Projection.cs` (what is known about it). Both are pure. What is discovered about a device is worked out again from all its records after each run, so the order of sources doesn't matter.
- A record is *whole* when the source knows the device itself (a hypervisor its VMs), or a *sighting* when it only saw an address (a firewall). Sightings of one device become part of it as soon as a whole record has their MACs, unless a person touched them.
- A whole record that is gone from a complete snapshot makes the device *Missing* at once. A sighting takes 7 days.
- Every decision of a person pins the records involved. The rules leave those alone.
- The review list suggests pairs with the same name or address, but only when one side has no MAC. Proxmox doesn't tell the MACs of its nodes, so expect a suggestion for each node until an agent runs there.
- Proxmox leaves out machines the token may not see, without an error. So a missing right makes the run incomplete.
- `dev/Sockless.Nexus.Fakes` is a made-up lab, used by the tests and for trying things in the browser.

### Phase 3: pfSense, reading

- [x] SSH connection: key pair, pinned host key, time limits, fixed scripts with data on standard input. For tests, pfSense's own PHP code in a container
- [x] Interfaces, VLANs, leases (ISC and Kea), reservations and ARP into networks and addresses
- [x] Network page: used, reserved and free addresses, and conflicts (one address, two MACs)
- [x] Added later: whether a device that is only seen on the network is there now, and which of its reservations it uses
- [x] Manufacturer names from the IEEE list, shipped with the app; randomised MACs listed apart

The facts are described for "a firewall", not for pfSense, so OPNsense fits in later.

**Done when:** a VM known from Proxmox and pfSense is one device, and a phone with changing MACs doesn't fill the inventory.

**Status: done, but never on a real pfSense.** Notes:

- `dev/fake-pfsense` runs pfSense's real PHP code (2.7.2 and a development version from December 2026) in a Linux container, behind real SSH. Only what FreeBSD provides is replaced: the PHP module and `arp`. So the functions and their answers are proven, and these are not: the shell and `sudo` of a real installation, and how it stores the key of a user.
- The script goes over standard input as one line of base64, and the values as JSON on the next line. The command never changes.
- It always runs as root, through `sudo` when the user isn't root. Whether reading would work without is not known.
- Leases come from pfSense's own function, which knows both ISC and Kea. The socket of Kea has moved between versions.
- Interfaces that share a MAC (VLANs, bridges) are told apart by name. An address goes to the interface where a source that knows the device puts it.
- The manufacturer list is updated with `dev/manufacturers/update.py`.
- A conflict on the network page needs MAC addresses that were seen around the same time. Docker gives a container another MAC each time it is made, so one with a fixed address on a macvlan leaves a row behind each time. Those say *Earlier*.

### Phase 4: Switches and access points, reading

- [x] Juniper: NETCONF session, then ports, VLANs, forwarding table and LLDP
- [x] UniFi: devices, ports, networks, clients; wireless clients linked to their access point
- [x] Switches entered by hand, for the TP-Link: ports, VLANs, PoE
- [x] UniFi switches: SNMP client for LLDP neighbours, the forwarding table and VLANs of ports. Added after the first release
- [x] TP-Link Easy Smart: ports, VLANs and power from its web page. Added after the first release
- [x] Other switches over SNMPv3. Added after the first release

**Done when:** every switch and access point is listed with its ports and VLANs.

**Status: done, but never on real devices.** Notes:

- UniFi gives one SNMP login to all its switches, so it is a part of the UniFi source, and Nexus asks every switch that the console lists. A switch in no list is never asked.
- Only SNMPv3, signed and encrypted. Versions 1 and 2c send their password in the clear. UniFi offers nothing newer than SHA-1 and AES-128.
- Which tables there are comes from recordings of real switches at the LibreNMS project, of three families. They name ports in three ways, but number them all like UniFi does. The recordings themselves hold real addresses and have another licence, so `dev/fake-unifi-switch` has made-up rows in the same form, behind the SNMP server of net-snmp.
- Juniper: the element names come from programs that read the same answers (Juniper's `py-junos-eznc` and `junoscriptorium`, and NAV). `dev/fake-junos` answers in that form, behind an SSH server that only knows old encryption. No session of a real switch was recorded yet.
- A switch with the newer VLAN syntax is recognised. Its ports are then shown without VLANs, and the run counts as partial.
- Addresses in the forwarding table of a Juniper switch become devices, since the first trial: without another source, the switch was the only device. They are only sightings, so a source that knows one better takes it over, and made-up addresses are listed apart. Those of UniFi switches don't, because UniFi lists its clients itself.
- The switch is known by its serial number, so another one on the same address is another device.
- UniFi has no VLANs of ports in its API, only the VLANs that exist. The port table shows what is known.
- **Online** (`Domain/Sightings.cs`) means seen in the latest reading: in the ARP table of the firewall, in the list of clients of UniFi, by a scan of an agent, or behind a port of a switch. A reservation alone never counts. It is only shown for devices that no source knows itself, and a source that stopped answering makes nothing online. A quiet device can be missing from a reading, so it says "Not seen now" with the last time, and not that it is off.
- When two sources see a client, a name from the firewall wins over one from UniFi: a reservation has a name that a person chose.

### Phase 5: Topology

- [x] Working out links: LLDP first, then ports where only one MAC is seen. A port with many MACs leads to another switch, not to each of them. When that switch can't be read, say "behind it, port unknown"
- [x] Switch page with port layout, and "where is this device plugged in"
- [x] Topology page: drawn as a tree, with a table as the equal alternative
- [x] Added later: the topology as a map, drawn from the root down, next to the tree and the table
- [x] Added later: one view at a time, with buttons for map, tree, table and devices without a known place. The map zooms out until all of it is in view
- [x] Added later: the internet above the router, also for a firewall in a virtual machine, and a map of networks and VLANs with what is in them
- [x] Protected paths: worked out from the topology, shown, and added to by an Admin
- [x] Added later: ports that lead to the internet, marked by a person. What is behind them isn't added as devices

**Done when:** a device's page names its switch and port, and says whether that was seen, worked out or entered.

**Status: done.** Notes:

- Connections are not stored. They are worked out from the records each time (`Domain/Topology.cs`), so they can't be out of date. Only what a person entered has a table, and it wins.
- The map is laid out on the server (`Features/Topology/TopologyMap.cs`) and is plain SVG. Devices with nothing behind them share a panel per kind of connection, or a switch with 40 of them would be 40 boxes wide. A connection that the tree leaves out, such as in a ring, is a curve.
- **An internet port** is entered by a person, and a collection never removes the mark. Addresses behind it are equipment of the provider or of its other customers, so they become no devices and are in no topology, whichever source or switch sees them. An address that the same switch also sees on another port counts as inside. Devices that were already there are never deleted by this: a person does that on the same page, and only those that nobody touched are offered.
- When a device is seen somewhere other than entered, its page says so. Being seen further up on the same way is no contradiction.
- A virtual machine counts as its host, because its address shows up on the port of the host.
- **A virtual router is drawn upside down:** the internet, the router, what it runs on, and then everything else. Otherwise the way to the internet would end in a box below a server. Before, such a router was in no view at all when nobody knew where its host is plugged in.
- **Which router leads to the internet**, pfSense says: an interface with a gateway, or whose address it doesn't choose itself. Those of a VPN don't count. One whose outer side is in a network of another router is behind that one. When no source says anything, a single router counts, and with several there is no internet on the map.
- What any source calls a router is one, because Proxmox VE calls the same machine a virtual machine.
- **The map of networks** (`Domain/Routing.cs`) is about addresses, not cables. The router of a network is who has its gateway address. A device without an address is in the VLAN of its port. The IPv4 and IPv6 ranges of one network share a box, and so does a VLAN that a switch knows. When two IPv4 ranges have the same VLAN number, they stay apart.
- Protected paths and "What stops without it" still go by cables. They already counted a virtual router as its host.
- A router among many addresses on a port is not taken for a switch in between. An access point is only taken for what its controller or LLDP puts on it.
- Protected are: every port between switches and routers, every port on the way from Nexus and the devices of Admins to what is managed, and the VLANs in which these have an address. An Admin says where Nexus runs, because it can't find that out from inside a container.
- What isn't known about a way is listed as a gap. Phase 6 has to refuse changes to ports and VLANs of a switch as long as there is one.
- The guideline page for these views is written on a branch of `sockless-guidelines` (`infrastructure-components`). It still has to be reviewed and released there.

### Phase 6: Changing devices

Juniper has the best undo, but a mistake there is felt by everyone. So the machinery is proven on a throwaway pfSense VM first, with the least risky change.

- [x] `DeviceChange`: the eight steps, protected paths, one at a time per device, "outcome unknown", audit. Tested against a fake device that fails at every step
- [x] Preview and confirm pages, change history per device, undo as a new change
- [x] pfSense: DHCP reservation and DNS name, from the device page
- [x] Juniper: port description, with a confirmed commit. Against the fake NETCONF server, including a dropped session
- [x] Juniper: port on or off, and VLANs of a port

**Done when:** a new device gets its name and fixed address from its own page, and a dropped connection halfway through a Juniper change leaves the old configuration in place.

**Status: done against fakes, never on a real device or a pfSense VM.** Notes:

- `Common/DeviceChange/DeviceChanger.cs` is the only class that gets an `IChanger`. A test fails when anything else asks for one, or when something other than a page asks for the `DeviceChanger`.
- Changes are off for each source until an Admin turns them on, with their password. Whoever changes something needs two-factor sign-in, unless `NEXUS_CHANGES_NEED_TWO_FACTOR` is `false`. Changes that can cut someone off ask for the password again.
- The password is asked in a dialog, only when it is needed. After that, or after signing in, it isn't asked again for 30 minutes in that browser (`Common/PasswordCheck.cs`). Using it doesn't make that longer. Turning two-factor sign-in on or off, and new recovery codes, always ask.
- Ports are only changed when nothing about the protected paths is unknown, and when the last collection is less than two hours old. Protected VLANs are not checked for a port: an unprotected port is on no path. They matter once VLANs themselves are changed.
- After "outcome unknown", Nexus reads again when the device can no longer change its mind, and says what it found. Until then nothing else is changed through that source.
- pfSense: only on 2.7.2, because the source of later releases is not published and the tests run its real code. The script also passes on the development branch. The address has to be outside the DHCP range, as pfSense itself demands. A name only gets into DNS when the firewall is set to do that, and the preview says when it isn't.
- Juniper: only Junos 12.3 and 15.1, the releases with the older VLAN syntax. "Tested" means the fake here. Ports that get settings from a group, a range or a bundle are refused.
- Before the first real change: a reservation on a pfSense test VM, and the description of an unused port, both by a person.

### Phase 7: Changing the rest

- [x] UniFi: power-cycle a PoE port, restart an access point
- [x] Proxmox: start, stop, name and tags
- [ ] pfSense: the undo timer, proven on the test VM. Then VLANs
- [x] Guided "new VLAN" across devices, as a list of single changes, with the TP-Link as a step by hand

**Done when:** a new VLAN reaches from the firewall to a port by following one list.

**Status: done against fakes, except for the firewall.** Notes:

- **pfSense's undo timer and VLANs are not built.** They run as root on the firewall, and there was no pfSense VM to prove them on. The firewall is a step by hand in the list, and Nexus sees at the next collection that it is done. Take it up again when there is a VM.
- An *action* (power off and on, restart) is not a setting: it can't be read back or undone. When contact is lost, the outcome stays unknown for good, and that doesn't block other changes.
- UniFi: only version 10, whose official API has these actions. Restarting is only possible for what is an access point and nothing else. The power of a port can be cycled when only an access point needs the port. UniFi rarely says on which port a device is, so enter that by hand first.
- Proxmox: only version 9. Changing takes a second API token, which collecting never gets. Machines are asked to shut down, and never switched off. Refused for what Nexus runs in or needs, for machines under high availability, and while Proxmox has a lock on them.
- A machine is found by its key in the inventory, not by its number, because Proxmox gives numbers out again.
- VLANs can be added to a Juniper switch and to UniFi. Nexus only removes one as the undo of its own change.
- The guided list stores nothing. Every step is worked out from what was last collected or entered. A port on a protected path stays a step by hand, also when only a VLAN is added to it.

### Phase 8: Racks

- [ ] Guideline first: add rack and floor map components to `sockless-guidelines` (see [below](#design-guideline-work))
- [x] Racks and items: position, height, front and back, half depth, 0U. Overlaps are refused by the server
- [x] Elevation drawing, front and back, with status; move by dragging or by form
- [x] Patch panels, cables and power (device → outlet → UPS), printable rack sheet and labels with QR codes

**Done when:** the real rack is in it, and everything also works with only a keyboard.

**Status: built; the real rack still has to be entered.** Notes:

- The guideline components are written, but not merged in `sockless-guidelines` yet. That is why the first box is open.
- Something is mounted in a rack once. Unit 0 means beside the units, for example a vertical power strip. Two half-depth items can share a unit, one in front and one at the back.
- Items don't have to be devices: a shelf or a blank panel is only a name.
- Something can be narrower than the rack: its width and its place from the left are in millimetres, out of 450 between the posts, always seen from the front. That way two or more things fit side by side.
- Something can stand on something else in the same rack. On a shelf it may share the units of the shelf; on a device it starts right above it, or takes no unit at all, such as a small computer on top of a server. It comes along when what carries it moves, and nothing moves when one of them doesn't fit. Dragged off, it stands on nothing. Its real height can be entered in millimetres: the units follow from it, where up to a quarter of a unit more doesn't take the next one. What stands on a shelf of half depth leaves the other side free, like that shelf. Putting it on something is done in the form.
- Patch panels, wall outlets and power strips are devices of their own kind, entered by hand. A cable goes from one port or socket to another, and Nexus follows it through panels and outlets to what is at the end.
- Entered cables don't feed the topology or the protected paths yet. Those use what was collected and what was entered as "plugged in at".
- The QR code on a label holds the address of the device in Nexus, so it stops working when that address changes.

### Phase 9: Floor maps

- [x] Upload a plan per floor, with the safety steps under Security
- [x] Place, move and remove pins for devices, racks and wall outlets; zoom and pan
- [x] Layers (network, wireless, power) and "show on map" from a device; a list of everything placed and not placed
- [x] Added later: names only where they fit, pins that overlap as one group, a layer for the smart home, searching, and one view at a time
- [x] Added later: rooms drawn on the map, placing something in a room, and what is in a room
- [x] Added later: power outlets added on the map itself, and phases (L1, L2, L3) of outlets and of what is wired

**Done when:** you can go from a device to its spot on the map, and from an outlet to its switch port.

**Status: done.** Notes:

- Pictures are stored in the database, so one backup has everything. Nexus writes them again as WebP, at most 4096 pixels wide or high, on white. What a photo says about where it was taken is not kept.
- A device in a rack is where the rack is. Something is on one map only, or on none. A virtual machine is where its host is.
- Pins are stored as a part of the image. Replacing the picture keeps them, so the new one needs the same cut-out.
- An outlet leads to its switch port through the cables that were entered in phase 8.
- Browsers don't store the pictures, like everything else in Nexus.
- Which names fit and which pins are a group is worked out in the browser (`wwwroot/js/pins.js`), because it depends on the size of the window and the zoom. Without a script, everything shows.
- A room on a map is only an outline. The room itself is a location, and is drawn on one map at most. Deleting the outline keeps the location; deleting the location takes its outline with it.
- **Phases** are entered for an outlet, or for something without a plug, such as a charger for a car. What is plugged in gets those of its outlet, through the power cables. What was entered for a device itself goes first, for one phase of an outlet that has three. Nothing measures or checks this.
- A power outlet is something else than a network outlet, which was called "Wall outlet" before. In files with devices it still is `WallOutlet`, and the old name is still read. Power outlets are listed apart from the other devices.
- Placing or moving a pin into a room fills in the location of the device or rack only when it has none, or one that the room is in, such as the floor. Any other location was chosen by a person: it stays, and the page shows the difference with a button. Drawing a room changes no device; the room has a button for everything in it that doesn't say which room it is in.

### Phase 10: Agent

- [x] Protocol, enrolment, report endpoint, list with version and last contact, revoke
- [x] Linux: hardware (SMBIOS), disks, interfaces, OS, LLDP neighbours where `lldpd` runs. As systemd service
- [x] Windows: the same, as Windows service
- [x] Network scan of its own subnet, for VLANs Nexus can't reach. Off by default, only networks an Admin has listed
- [x] Install commands, container image, update notice
- [x] Agents update themselves to the version of Nexus

The agent runs with as little privilege as it can. Reading serial numbers on Linux needs root, so it says what it couldn't read instead of failing.

**Done when:** a physical server enrols with one command and lands on the device its MAC was already known by.

**Status: built. Tried on a systemd machine in a container, not on a physical one.** Notes:

- An agent is stored as a source that reports by itself. Matching, history and "missing" work as for every other source.
- **What an agent says is not trusted.** Its word ranks below every system that an Admin connected. It can't call itself a switch. What it hears over LLDP shows where it is plugged in, but no protected path leads through it.
- An agent that is silent doesn't make its machine missing. It may only be switched off. See phase 11 for how Nexus learns which machines come and go.
- On Linux it runs as a user that only exists while it runs, without any capability. Root hands over the credential and the serial number at the start, and that is all root does. Not with `LoadCredential` of systemd: that doesn't work in LXC.
- In a container, the kernel shows the serial number and disks of the machine below. The agent leaves them out there, or Nexus would take the container for its host.
- The scan asks for the MAC address of each address, and tries no ports. The Admin picks from the networks the agent says it is in, and the agent refuses any other. At most 1024 addresses for each network.
- **Updates:** Nexus decides the version, which is always its own, so agents wait until Nexus is updated. The agent has no rights to replace itself, so a timer (systemd) or scheduled task (Windows) runs `update` every hour as root or SYSTEM.
- The files come from GitHub, or through Nexus when that fails. Nexus is not trusted with them: they are signed by the release workflow, together with the version, and the updater refuses anything else and anything older. So whoever takes over Nexus can't put another program in the place of the agent. Since phase 15 it can order software, though: see [Security](#security). The key is in [releasing.md](releasing.md).
- A version that doesn't run for 20 seconds is taken back, and not tried again for a day. Containers don't update themselves: that would need the Docker socket.
- **Not tried:** installing the Windows service, and a physical Linux server. Reading on Windows was tried, and needs no admin rights.
- There is nothing to download until the first release (phase 13). Until then, build it: `docker build -f deploy/Dockerfile.agent --target binary --output . .`

### Phase 11: Events and alerts

- [x] History of events per device and for the whole lab
- [x] Alerts by webhook and email: unknown device, device missing, source or agent silent, address conflict, certificate or host key changed, a change that was undone or has an unknown outcome, warranty ending
- [x] Dashboard: what is new, what is missing, sources, what needs review
- [x] Added later: virtual machines show whether they are running, and machines that come and go give no alert

One message when it starts and one when it is solved, as in Gate. New devices only alert after the first complete collection, or the first run sends hundreds.

**Status: built.** Notes:

- A device is new until a person says that they know it, or enters something about it. For a source whose first run was never complete, nothing counts as new.
- Phones that make up an address are a kind of their own, off by default, and new for a week.
- Only what was replaced goes into the history. That a source stops saying something often only means that it couldn't read it. IPv6 addresses are left out, because many devices take a new one every day. Kept for a year.
- An address conflict needs two devices that were both seen with it, in a network that Nexus knows, for 45 minutes. A reservation or an old lease proves nothing.
- One failure of a source is not a problem yet, two are. An agent gets some time after Nexus itself was off.
- No "solved" when a person ended it, such as by retiring a missing device.
- **Machines that come and go:** an agent that was silent and came back on 3 different days in the last 60 is expected to do that. It then shows as "Away", and gives an alert only after 1.5 times its longest absence: at least 4 days, for a long weekend, and at most 14.
- Nexus doesn't get used to that for servers, storage and routers, because one that keeps going off has a problem. An Admin can choose per agent: learn, always an alert, or never one.
- An absence only counts when Nexus saw the silence itself for a while. Otherwise a night in which Nexus was off would count for every machine.
- A virtual machine that its host says is shut down still gives an alert when its agent is silent, with that in the message. A crash looks the same.
- Devices choose their own names, so messages cut them off and escape them.

### OPNsense (no fixed place)

- [ ] Reading, with the same facts as pfSense, against an OPNsense VM
- [ ] The same changes as pfSense, through its API

Best done right after Phase 7, while the firewall parts are fresh. It can wait or be dropped without holding anything up.

### Phase 12: Suite

- [x] Port: container hosts and their containers, from a read-only inventory API in Port
- [x] Gate: which device serves which site, from a read-only hosts API in Gate
- [x] Exposures: every site with who gets in, the container that answers, and the way to the device and its switch port
- [x] Added later: the exposures as a map, with buttons to switch between map, table and container hosts
- [x] Nexus API with read-only tokens, so Gate and Port can show a device's name for an address
- [x] OpenID Connect sign-in
- [ ] Template for Nexus in Port, as for Gate

Each API is work in its own repository, following that repository's rules.

**Status: built, except the template in Port.** Not tried against a real Gate or Port yet. Notes:

- **Containers are not devices**, except those on a macvlan. They are made again with every update, so they would flood the inventory, the history and the alerts. `ContainerHost` and `Site` are tables of their own, filled by `Reconciler`.
- **A container on a macvlan is a device**, because others see it on the LAN. Port tells its MAC address, and the key is its host and name, so another MAC address after an update leads to the same device. MAC addresses from before Port told them stay apart: only their IP address would connect them, and that proves nothing. On an ipvlan it has the MAC address of its host, so it is no device.
- **An address or name proves nothing**, so `Domain/Exposure.cs` works out where a site leads each time a page is shown, and stores nothing. It follows an address to a published port, a container's own address or a device, and a name to a container or service. When more than one fits, it says so and picks none. It never looks up names.
- **Which device a container host is**, a person says. Until then the page says "by its address". Merging devices moves that along, and an endpoint that disappears keeps it.
- **An endpoint that Port can't read** keeps the containers known before, and says from when they are.
- **An access policy of a kind that Nexus doesn't know** counts as open to the internet.
- **History:** a site that is new, gone, open or closed, or that leads somewhere else. Not for the first run.
- **The map** is laid out on the server (`Features/Exposures/ExposureMap.cs`): who gets in, the address, what answers and what that runs on. It has a box for every row of the table, so a closed path of an open site hangs at the local network.
- **Not built:** ports that the firewall forwards by itself, ports that swarm services publish on every node, and an alert for something newly exposed.

- The API has one address, `/api/v1/devices`, with a filter for an IP or MAC address. A token only opens that, and only a hash of it is stored.
- OpenID Connect works as in Gate: the provider decides the role at each sign-in, and an account there never opens a local one with the same name.
- An account from a provider can't change devices, whatever its role: Nexus can't check its password or second step.

### Phase 13: Release

- [x] Release workflow, backup and restore scripts, README with setup per vendor
- [x] Security review
- [x] The first release: 2026.12.1
- [ ] A trial against the real lab. Changes stay off until reading has run for a while

Something installable is useful much earlier: the release workflow can be moved to right after Phase 3.

### Phase 14: Address management (IPAM)

- [x] Every VLAN that a source knows is a network, also without a range
- [x] Address plan of a network: used, reserved, DHCP, gateway and free, with the first free address
- [x] Reserving addresses and ranges, by hand
- [x] DHCP pools from pfSense
- [ ] DHCP pools from UniFi, when it is the router. Its schema has to be checked for them first
- [ ] Networks and free addresses in the API for other programs

**Done when:** all networks and VLANs of the lab are listed without typing them in, and a free address can be found and kept.

**Status: built, except for what is open above.** Notes:

- Two sources mean the same network when the range is the same, or when one only knows the VLAN and the other a range with that VLAN. So VLAN numbers are taken to be unique in the whole lab.
- The first source that knows the range names it. Others only fill in a VLAN or gateway that this one doesn't give. A network that a person saved is left alone, except that a VLAN entered without a range gets the range.
- A firewall often doesn't know the VLAN of an untagged interface. Then its network and the VLAN of the switch are two, unless the switch has an address in that range. A person puts them together by entering the VLAN at the network.
- On a Juniper switch, `vlan.1` need not be VLAN 1. Which one it is comes from the extensive form of `get-vlan-information`.
- Networks that an agent reports are not used: they would decide about protected paths, and an agent can say anything.
- Reserving only writes it down in Nexus. A reservation in the DHCP server is still a change on the firewall, from the page of a device.

### Phase 15: Software

- [x] Inventory of installed software, with waiting updates: Debian, Ubuntu and Proxmox (apt), and Windows (Windows Update and winget)
- [x] Install, update and remove a program, install all or only security updates, and restart, with a preview from the machine itself
- [x] Rules: which machines install updates by themselves, which updates, on which days and hours, and whether they may restart
- [x] Known vulnerabilities (CVE) of what is installed, with those used in attacks first, and alerts
- [x] Severities from NVD, for lists that give none
- [x] What Sockless Port found in the images of containers
- [x] News from CERT-EU and CERT-SE, with what may be about something here
- [x] Several machines at once: choose machines, or a program wherever it has an update, and confirm all previews together
- [x] What a machine says while it is at work, live on the page
- [x] Whether a newer release of Debian, Ubuntu or Proxmox VE is available, and when the support of a release ends, with an alert
- [ ] The same for Windows
- [ ] A trial on a throwaway Windows machine: installing updates, and winget as SYSTEM
- [x] Apps from the Microsoft Store in the inventory, such as Minecraft
- [x] Programs on Windows that one user installed for themselves, with the name of the account
- [x] A trial on a throwaway Windows machine with `dev/try-user-updates.ps1`: whether SYSTEM can update them through winget in the session of that user
- [x] Updating those with a preview
- [x] A trial on a throwaway Windows machine with `dev/try-store-updates.ps1`: whether SYSTEM can update apps from the Store
- [x] Updating apps from the Store with a preview
- [ ] A trial of both with the real agent on a throwaway Windows machine
- [ ] Other systems: dnf, and what else turns out to be needed

**Done when:** a Debian and a Windows machine install their security updates at night by a rule, and the list of vulnerabilities gets shorter by it.

**Status: built. Tried from start to end on Debian 12 with systemd in a container. On Windows, only reading was tried.** Notes:

- **The agent that reports still has no rights.** Changing is done by a second part, `sockless-nexus-agent work`, as root or SYSTEM. A timer starts it every minute (every two on Windows). It asks `POST /api/agents/work` whether there is an order, and mostly ends at once.
- **An order is typed**, never a command: plan or apply, one of a few actions, and names that both sides check.
- **The machine makes the preview**, because only it knows what a package drags along. Before it applies, it works it out again, and stops when that differs from what was confirmed.
- **An order is given once.** When it got lost, or the machine stopped halfway, Nexus says "failed" or "unknown" and never repeats it.
- **There is no undo.** The pages say so.
- **Live:** the worker sends what apt, Windows Update or winget says to `POST /api/agents/work/progress`, about once a second. Nexus keeps the last 500 lines with the job. Over SignalR (`/live/software`) it only tells open pages that something moved. They load their part again, with the usual checks. The work never waits for this, and what was said while Nexus restarted follows later.
- **Releases of systems** are only shown, never installed: that changes the package sources, asks questions and can remove packages. The next one is always one step further, and for an Ubuntu with long support only once Ubuntu itself offers it. The end of Debian is that of its long term support. Proxmox VE says that it is Debian, so it is known by its package `pve-manager`; its list comes from endoflife.date, because Proxmox publishes none for programs. Proxmox Backup Server was added in phase 29, in the same way. Nothing is shown for Mail Gateway.
- **winget as SYSTEM** doesn't get the folders of the packages it needs from Windows, and ends with `0xC0000135` where nobody installed the runtime of Visual C++. The agent reads them from the manifest of winget and puts them on its path. When winget still fails, the updates of Windows go on without it, and the preview says so. A machine without winget, such as Server Core, only gets the updates of Windows, and that is no problem to report.
- **Apps from the Microsoft Store** are read from Windows, for all users, without saying whose they are. The Store itself is never asked while collecting: looking for updates may already start them. So Nexus doesn't know which have an update, and says so. An app that winget knows too is listed as a program of winget.
- **Updating apps from the Store** works as SYSTEM, one app at a time, although Windows doesn't support it officially. In the trial one app was updated and nothing else changed. The Store doesn't tell the new version beforehand, so the preview says "newest in the Store", and the versions are read again afterwards. Asking the Store what has an update isn't used, because in the trial one app was updated meanwhile, and nobody knows whether that came from asking. Neither is the scan for managed machines, which updates more than what was chosen.
- **Web apps** that Chrome, Edge, Brave and others install are in the list of Windows like a program, often with the same name as one. They are recognised by how they are removed, are listed as "(web app)", and never get an update of winget.
- **Updating programs of one user** runs winget in the session of that user, started by SYSTEM, without a window and without the rights of an administrator. The script for it never changes, and the id and version come on its standard input. What comes back may be anything that this user wants, so the id, the version and the amount are checked. Where everything that a user starts has the rights of an administrator, nothing is started for them.
- **Neither is part of "all updates"** or of a rule. Somebody has to choose them. A rule mostly runs when nobody is signed in, and the Store mostly updates its apps by itself.
- **An installer can fail and still leave the new version in the list of Windows.** That happened in the trial, with the program open. So when winget or the Store reports a failure, it counts as not done, whatever the version says, and the result mentions both.
- **The history and alerts** only say "a program of one user". The audit log, which is for Admins, names it.
- **Programs of one user** are in the registry of that user, which Windows only has at hand while they are signed in. After that, the last list stays, as long as they have a profile on the machine. Operators and Admins see the account. Viewers can read the history, so these programs are never in it. winget as SYSTEM doesn't see them, so it is asked in their session. Programs that a user installed from an MSI may be missing, because Windows can keep those elsewhere.
- **Several machines at once** is one `SoftwareJob` per machine with the same `BatchId`. Each machine makes and checks its own preview, as always. The confirmation counts for exactly the previews that were on the page, and is only possible when none is still to come. A machine that can't take part is left out with the reason, and doesn't stop the others.
- **A host is not restarted together with what runs in it**, or it could cut off a guest in the middle of an update. Its updates go on without the restart.
- **Rules:** an Admin confirms the rule, with the password unless it was entered shortly before, and again after every change to it. It starts once per window, by the clock of the machine. An update that would remove something is refused, and gives an alert.
- **Protected paths:** a machine that Nexus or an Admin needs is never restarted. Updating it is allowed, with a warning in the preview, for a machine that never gets updates is worse.
- **Vulnerabilities** come from the security tracker of Debian, the OVAL files of Ubuntu, the monthly documents of Microsoft, and the list of CISA of what is used in attacks. Versions are compared by the rules of Debian, or by the build of Windows.
- **Not covered:** applications on Windows, because no list names them the way winget does; and packages from other sources, such as those of Proxmox itself. Ubuntu only lists what has an update.
- **Never a request about one vulnerability or program.** Only whole lists are fetched, and always the same ones, whatever is installed. A test watches that.
- **Severities:** Debian mostly gives none, so the one of NVD is used there. NVD has a file for each year, some 250 MB together. They are read once, and then only what changed, 3 MB a day. The severities of all 400,000 or so are kept. GitHub was compared: 160 MB every day, and it rated 79% of the open ones of Debian, against 90% by NVD. It had only one that NVD didn't.
- **Containers:** Port scans images with Trivy and gives the result at `/api/inventory/images`. Nexus doesn't compare them itself. Only what has a solution comes with details. What somebody accepted in Port is left out.
- **CERT-EU and CERT-SE** write for people. They name products, but not in a way that can be compared with an inventory. So Nexus only says when an advisory names a vulnerability that was found here, or when its title names the maker of a device. No alert, because a maker alone says little.
- Not OSV: its files for each release of Debian and Ubuntu were out of date, and the complete ones are too large.
- A container image of the agent only reports. It has no part that changes software.

### Phase 16: What stops without it

- [x] What goes off with a device: what runs on it, and what gets its power from it, also over the network cable
- [x] What loses the network, with other ways taken into account, and patch panels
- [x] The sites and containers that stop with it
- [x] An order to shut down in
- [x] What Nexus can't tell, on the same page
- [x] Weak points: a list of all devices by how much needs them
- [x] The same summary in the preview of a change that restarts or cuts off something

**Done when:** the page of a switch, host or UPS leads to a list of everything that needs it, with the reason for each, and it is right for the real lab.

**Status: built.** Not compared with a real network yet. Notes:

- Worked out each time from the topology, the hosts and the power cables (`Domain/Outage.cs`). Nothing is stored, and nothing is changed.
- **Off and cut off are different.** Something with two power supplies goes off with the last one. Behind a UPS, the page says that it lasts until the battery is empty.
- **Only what passes on traffic is a way:** routers, switches, access points, and what others are plugged into. A server with a cable in two switches doesn't keep them connected.
- **Without the router**, the largest piece that still has a switch counts as the network. The page says that networks may not reach each other or the internet.
- Virtual machines that are shut down are left out, and phones that make up an address are only counted.
- Network cables that a person entered only count for what goes through a patch panel or wall outlet, because the topology doesn't use them.
- **Weak points** puts what takes a router with it first, because its own numbers can be low, and then counts devices. It only works out devices that something can need (`Outage.Needed`). With 1,000 devices that took a third of a second.
- **Previews** say it for shutting down a guest, restarting an access point or a machine, and turning a port or its power off (`Common/DeviceChange/OutageLines.cs`). It only informs: what is refused is still decided by the protected paths. Not for the VLANs of a port, where it isn't known who still gets through.
- **Not followed:** DNS, DHCP, shared files, and other programs that need each other. The page says so.

### Phase 17: Backups of configurations

- [x] pfSense and Juniper EX: a copy every day, when something changed
- [x] What changed between two copies, with secrets hidden, and what Nexus changed itself in that time
- [x] Download, history and an alert when it fails
- [ ] Tried on a real firewall and a real switch
- [ ] OPNsense, when it can be read
- [ ] An alert for a change that didn't come from Nexus

**Done when:** a change made on the firewall itself shows up the next day with what it was, and a downloaded copy can be put back on a test VM.

**Status: built, not tried on a real device.** Notes:

- **A reader of its own** (`IConfigReader`) next to the collector, so that collecting still never sees the whole file. Like a collector, it can't change anything.
- **pfSense:** the file `/cf/conf/config.xml`, as it is. The part `revision` only says when it was saved, so a difference in that alone is no new copy. Its text says who changed something last, and is shown with the copy.
- **Juniper:** the active configuration as text, as `show configuration` gives it. Its user needs `view-configuration`, and `secret` for a copy that has the passwords in it. The class `read-only` has neither.
- **Hiding secrets** goes by the names of settings and by what values look like. It rather hides too much, but can't know every package. So the pages are only for Admins.
- **The history** says that something changed and how many lines, not what. Everyone can read it.
- **Putting a copy back** is up to a person, on the device. Nexus doesn't do it: that would be a change without a preview.
- Kept: the newest 100 different copies of each source. They go when the source is deleted. Backups stop when its address changes.

### Phase 18: Power

- [x] Shut down a machine with an agent, also several at once
- [x] Wake a device over the network, through a machine with an agent
- [ ] Tried on real machines: Linux, Windows, and a device that wakes up
- [ ] See from here whether Wake-on-LAN is turned on

**Done when:** a server is shut down from its page, and woken again from there.

**Status: built.** The packet was seen to arrive between two containers. No real device was shut down or woken yet. Notes:

- **Both are orders for the worker of an agent**, like software in phase 15: a preview, a confirmation, once, and never repeated. Nobody can put them on a schedule. The only rule that shuts something down is the one of a UPS, in phase 24.
- **Shutting down** follows the rules for a restart: the password, never what Nexus or an Admin needs, and not a host together with what runs in it. The preview says who feels it, and whether Nexus could wake the machine again.
- A worker that can't tell Nexus that it shuts down doesn't, also not later. Otherwise a machine that somebody turned on again would go off at once.
- A machine that was shut down from here gives no alert that its agent is silent.
- **Waking takes a sender in the same network**, because the packet doesn't pass a router. Nexus itself mostly runs in a container that isn't in it. So a machine with an agent sends it, one where changes are allowed.
- The sender is chosen by the networks that agents say they are in. When an agent is wrong about that, the packet goes nowhere. It refuses a network that it isn't in. Networks larger than /22 don't count, as with the scan.
- **Nothing answers the packet.** So the result is that it was sent, and not that the device woke up.
- Not offered for virtual machines, which their host starts, or for addresses that a phone made up.
- A worker says whether it knows these orders, because an older one can't read them.
- Without an agent, only virtual machines in Proxmox can be shut down (phase 7). There is no safe way to do it for a device that has neither.

### Phase 19: NAS

- [x] QNAP: model, serial number, software, memory, ports and disks, over SNMPv3
- [x] The inventory tried on a real NAS
- [x] Health: status and temperature of disks, RAID groups, volumes and how full they are, fans and power supplies
- [x] Alerts for a failing disk, a degraded RAID group and a nearly full volume
- [ ] The health tried on a real NAS
- [ ] A drawing for volumes and their health in the guidelines, before it is built here. Until then it is a table with badges

**Done when:** a NAS is listed with its disks, and a failing one gives an alert.

**Status: built.** The inventory works on a real NAS. The health was only read from a fake. Notes:

- Bridges and bundles call themselves Ethernet, so only names such as `eth0` tell the real ports apart. The others are shown when they have an address, except those of the NAS's own containers.
- An expansion unit is not a device of its own. Its disks are listed with the NAS, with the number of the unit.
- Disks on USB are said to report "Abnormal" although they only don't have SMART. That gives no alert. Nexus knows such a disk by "USB" in its model, which was not seen on a real one.
- RAID groups and volumes say how they are in words that QNAP lists nowhere. Nexus looks for parts of words, such as "degraded" and "fail". What it doesn't recognise is shown as it is, and gives no alert.
- Rebuilding is still a problem, because another disk that fails can take everything with it. Synchronizing is not.
- A volume is nearly full from 90%, and the alert ends below 88%. A pool that is given out completely is normal, so that gives none.
- "Failed" is not believed for a fan that turns, or for the only power supply: then the NAS wouldn't answer.
- Each part has an alert of its own. Taking a bad disk out ends its alert, but nobody is told that it is solved.
- Old models without SNMPv3 are entered by hand.

### Phase 20: Home Assistant

- [x] Version, waiting updates, problems and the last automatic backup, with the token of a user who isn't an administrator
- [x] Alerts for problems, and one for all waiting updates of an instance
- [ ] Tried on a real one

**Done when:** a waiting update or a problem in Home Assistant gives an alert in Nexus.

**Status: built.** It was only read from a fake, written from the source of Home Assistant 2026.12. Notes:

- The host details, add-on list and backup list of the Supervisor need an administrator. They are not read: its updates and problems reach every user as entities and repair issues.
- The lists of entities and problems are not in the public documentation of the API. When a version changes them, the run fails and what was known stays.
- Of the entities, only updates of the Supervisor and HACS, the last backup, and one of each Thread device (phase 21) are read one by one. The rest would tell who is at home.
- It says no id or MAC address to such a user, so a person merges it with its virtual machine once.
- While it starts, the run fails: it doesn't know its updates and problems yet, and they would look solved.
- Problems that a person ignored in Home Assistant are left out.

### Phase 21: Zigbee

- [x] Zigbee2MQTT: devices, how they are doing, and their network
- [x] SLZB coordinators: their radios for Zigbee and Thread
- [x] A page with the devices, the networks or the radios, one at a time
- [x] Alerts for devices that are offline and batteries that are nearly empty
- [ ] Both tried on real ones
- [x] Which router each device goes through, with a button that has Zigbee2MQTT ask the whole network
- [x] Matter devices that use Thread, from Home Assistant, in a list of their own and with an alert when one is offline

**Done when:** every Zigbee device is listed with its state, and one with an empty battery gives an alert.

**Status: built.** It was only read from fakes, written from the source of Zigbee2MQTT 2.14 and of SMLIGHT's own library, pysmlight 0.6.3. Notes:

- Nexus reads the frontend and not the MQTT broker. The broker doesn't keep battery and signal by default, and it would need one more library.
- The frontend tells everything to whoever connects. A message to it is a command, so the collector has no way to send one.
- Questioning the network is not a change, but it keeps the network busy for minutes. So it is no part of the collector: an Operator presses a button, there is no schedule, and it is in the audit log. It is the only message that Nexus sends to Zigbee2MQTT.
- A device that moved is often still in the list of its old router. The strongest counts. Routers have several ways, so for those only who they hear is shown.
- What stops without a router isn't worked out from it: its devices look for another one.
- The border router add-on of Home Assistant has an interface of its own, but it asks for no password, tells the key of the network and can change it. So nobody should open it to the network, and Nexus doesn't use it. The commands of Home Assistant for the border router and for the map of the network need an administrator.
- What is left for a normal user is the list of devices, and for one Matter device at a time how it is connected. For that, Home Assistant sends the device a question, which costs a battery a little. So Nexus asks each device once, and again after it restarted. One that didn't say is asked again after an hour, and makes the run partial until then.
- Whether a Thread device is online comes from Home Assistant without asking the device: its entities are "unavailable". What else they say is thrown away.
- Thread devices that Home Assistant doesn't control over Matter stay unknown.
- What devices measure and switch would tell who is at home. It is thrown away in the collector, and never stored.
- Nothing marks the end of what the frontend tells. It is there when every device in the list was heard. When some are missing after 20 seconds, the run is partial.
- The IEEE address says which device it is. It is longer than a MAC address, so it isn't one here.
- Devices hang from their coordinator, also those that go through a router. So the topology and "What stops without it" work.
- They are devices like any other, with an own kind that the list of devices shows apart.
- Zigbee2MQTT and the box don't say that they mean the same coordinator, except by an IP address. So a person merges them once.
- Without HTTPS, a token or password is only sent after an Admin allowed it for that source.

### Phase 22: Smart home

- [x] Kinds for what is in a smart home: smart plug or switch, light, sensor, remote control, thermostat, blind, lock, speaker and appliance
- [x] Zigbee and Thread devices get theirs from what Zigbee2MQTT and Home Assistant say that they can do
- [x] Types of your own, with a name and an icon, added by an Admin
- [x] Icons for household devices that Heroicons doesn't have, drawn in the same style
- [x] A page with all smart devices, whatever they are connected with, and one with the devices that have no kind yet. Several can get one at once
- [ ] Reading devices on Wi-Fi with an interface of their own. Which brands is an open question
- [x] Lights and plugs switched on and off through Home Assistant, with one press
- [x] Choosing which ones, with the device recognised by its address where that is possible
- [ ] Tried on a real Home Assistant

**Done when:** every plug, light and sensor is on one page with its kind, and can be switched from there.

**Status: built, except for reading devices on Wi-Fi.** Switching was only tried against a fake, written from the source of Home Assistant 2026.12. Notes:

- The token of Home Assistant can switch everything there, and can't be limited. So the limit is in Nexus: only lights and switches, and only those that an Admin chose.
- One press is enough, for Operators too. The rest is as with every change: read the live state, switch, read it back, record who did it. When the device doesn't say that it switched, Nexus switches it back.
- A plug on which something depends needs a preview by an Admin: when it was marked as important, or when a power cable leads from it to something that isn't in the smart home. When Nexus or an Admin needs what hangs on it, turning it off is refused.
- Home Assistant can also switch the ports of a network switch. That would be a way around the protected paths, so what comes from UniFi and the like is left out, and only devices of the smart home can be chosen.
- In Home Assistant, a name such as `light.desk` can go to another device. So Nexus stores the id of the device too, and refuses when the two no longer belong together.
- A device is recognised by its MAC, Zigbee or Matter address, never by its name. For the others an Admin chooses it.
- Nexus shows no state, on or off, and stores none. Only what was switched from here is in the history.
- Home Assistant comes out every month. Nexus switches on 2026.12 and everything newer, because the result is read back each time.

- A type of your own is only a name and an icon. The topology, protected paths and changes depend on the built-in kinds, so a type counts as a smart home device or as "other" there.
- Its name can't be that of a built-in kind, because files with devices only have the name.
- A type that is in use can't be deleted, also not when only retired devices have it.
- Zigbee2MQTT says what each model can do. Only that is read, not what the device measures. Settings such as a child lock look like a lock too, but theirs isn't called "state".
- Choosing a kind for several at once only works for devices on that page. So no switch or router becomes a lamp by accident, and drops out of the protected paths.
- The API gives the built-in kind under `kind`, and the type of your own under `type`. Zigbee and Thread devices no longer all say `SmartHome` there.

### Phase 23: Servers with a BMC, and Intel AMT

- [x] Reading a server over Redfish: what it is, its ports, its BMC, and whether it is on
- [x] Fans, power supplies, temperatures, voltages, memory and disks, with alerts
- [x] Computers with Intel AMT (vPro): what they are, whether they are on, and turning them on or off or resetting them, with a preview
- [x] HTTPS by default. HTTP only for a source where an Admin ticked the box for it
- [x] Reading both tried on a real one
- [ ] Turning a real computer on and off through Intel AMT
- [x] Turning a server on or off or resetting it through its BMC, with a preview
- [ ] The same tried on a real server
- [ ] Newer BMCs that only have `ThermalSubsystem` and `PowerSubsystem`

**Done when:** a server is listed with its health, and a failing fan gives an alert.

**Status: reading is built, and power through both.** Reading works on a real server and a real computer, the latter over HTTP. HTTPS with AMT, and turning on or off, were only tried against a fake. Notes:

- The server and its BMC are one device. The BMC is a management port of it, so its address doesn't show up as a stranger.
- It goes together with an agent on that server by the system id, or else by a network port. Proxmox says neither of its nodes, so without an agent a person merges them once.
- The agent knows better what a network port is called, and the BMC knows how the disks are. The page of the device shows both together, with a disk recognised by its serial number.
- While the server is off, its fans stand still and its voltages are gone. That is not a problem, so what they say is left out.
- An empty connector for a fan or a sensor is left out too. So a fan that is unplugged may only disappear, without an alert.
- What a licence or the role doesn't allow is a note and doesn't make the run partial, because it stays that way. An error does.
- A warning of a sensor has to last 20 minutes, because it can come and go with the load. A critical one gives an alert right away.
- Many BMCs have a second network port to the server itself, with the same made-up address on every board. It is left out.
- Turning on is allowed for every computer with a BMC or AMT. Turning off and resetting follow the protected paths, with one difference: a device that Nexus only reaches through its BMC or AMT may be turned off, because those keep answering. One that Nexus also reaches through its system, such as a Proxmox node that is a source, stays refused.
- Redfish has no version to go by, so Nexus only does what the BMC itself lists as possible for its reset, and refuses when it lists nothing.
- Both cut the power, and never ask the system to shut down. The preview says so, and lists what stops.
- An action is asked once. When the answer gets lost, the outcome is unknown and Nexus doesn't try again.

### Phase 24: UPS

- [x] The agent reads the UPS on its machine, from NUT or from Eaton UPS Companion
- [x] A UPS is a device of its own, with its battery, load and how long it lasts
- [x] Alerts: on battery, nearly empty, needs a new battery, overloaded, on bypass, another alarm, can't be read
- [x] A power cut is reported at once, and not with the next report
- [x] NUT tried with a real UPS
- [ ] A real power cut
- [x] How long the battery lasts, on the page of what stops without a device
- [x] All UPSs side by side, and which machine reads each
- [x] Machines with an agent shut down when the battery runs low, under a rule that an Admin confirmed
- [ ] That tried in a real power cut

**Done when:** pulling the plug of a UPS gives an alert within a minute or two, and plugging it in again solves it.

**Status: built.** Eaton UPS Companion and NUT were both read on a real machine. A power cut was only tried in the tests. Notes:

- **Only through an agent, and only on its own machine.** So the server of NUT doesn't have to be open to the network, and nobody enters a password: reading needs none. Nexus never turns off a UPS or its outlets.
- NUT answers on port 3493. The agent looks at the machine itself first, and then at its other addresses, because it can be told to listen on one only.
- Eaton UPS Companion has no documented API. The agent asks what its own page asks, in the way of the [Python library](https://github.com/sockless-coding/eaton-ups-companion) for it. Its time is in seconds, and what it calls nominal power is in volt-amperes.
- An agent reports every 15 minutes. With a UPS, it also looks at that every 15 seconds, reports at once when its state changes, and every 2 minutes while on battery. Those early reports leave out the software.
- **Losing the USB cable is not losing the UPS.** What it said before is kept, and an alert comes after 10 minutes, because some connections drop for a minute now and then.
- NUT can list one UPS under two names, with its driver `dummy-ups` as a repeater, because some NAS only ask for a fixed name. The agent leaves out such a copy when the original is on the same machine. A copy of a UPS on another machine is kept.
- A UPS that was never read, or that was gone, is left out while it can't be read. Nothing is known about it, and right after a start a copy can't be told from the original.
- Software that is installed but doesn't answer makes the report incomplete, so the UPS doesn't count as missing.
- A UPS is recognised by its serial number, and by its name in NUT when it has none. With neither of them different, a new UPS in the place of an old one looks like the same device.
- **Shutting down with a UPS** is one rule per UPS: the machines, and at how many minutes or percent. It is off until an Admin confirms it with the password, and any change takes that back. The page shows per machine who is affected, and which ones stay on because Nexus needs them.
- The order is given when the worker of a machine asks, every minute or two, so there is no connection to machines. With reports every 2 minutes on battery, it can take up to 5 minutes. That is why fewer than 5 minutes can't be chosen.
- It only listens to the agent that read the UPS when the rule was saved, and only to what that said in the last 5 minutes. Another agent that claims the same UPS can't shut anything down. The agent in the rule can, though: whoever takes over that machine can shut down the others in it.
- What runs in a machine goes first, and the machine that reads the UPS last. Nobody waits longer than 5 minutes, and not at all when the UPS says that it is nearly empty.
- Once in each power cut. An order that never arrived is given again, three times at most. Somebody who turns a machine on again keeps it on, until the power was back in between.
- **It is no replacement for NUT or the Eaton software on the machine itself.** It needs Nexus and the network to have power, and it never shuts down the machine of Nexus.
- Nobody hears about a power cut when Nexus or the network goes off with it. The switch and the server of Nexus belong behind a UPS too.

### Phase 25: Backups of machines

- [x] Proxmox Backup Server: datastores, jobs, and the backups of each machine
- [x] Veeam Backup & Replication 12 and 13: repositories, jobs, and the backups of each object
- [x] A page with what is backed up, what isn't, the jobs or the stores, one at a time
- [x] The backups of a machine on its own page
- [x] Alerts: a job that fails, a damaged backup, a store that can't be used or is nearly full, and a newest backup that is too old
- [x] Veeam through the agent and PowerShell, for licences without the REST API
- [ ] All of them tried on real ones
- [ ] A person says which device a backup is of, for Veeam and for the files of a host

**Done when:** a virtual machine without a recent backup gives an alert.

**Status: built.** Both were only read from fakes, written from the API description of Proxmox Backup Server and the specification of Veeam's REST API. Notes:

- This is something else than phase 17, where Nexus itself keeps the configuration of a firewall or switch. Here it only looks at what others keep.
- Both are read with rights that can't change anything. Nexus never starts, deletes or puts back a backup.
- **A backup belongs to a machine by its number in Proxmox VE**, together with whether it is a virtual machine or a container. When two clusters use the same number, nobody can tell, and it is left open. A name or note never decides it.
- So backups by Veeam, and files of a host, are not linked to a device. The list of machines without a backup says that it doesn't look at those.
- Proxmox VE plans its own backups, and Proxmox Backup Server doesn't hear of one that never came. That is why the age counts. The limit is 8 days at first, for who makes one every week.
- The age is counted until the server was last read. When the server is out of reach, there is an alert for that, and not one for every machine.
- When Nexus doesn't know the machine, the alert for an old backup ends after 14 days. Otherwise what was thrown away would give one forever.
- A backup that is being made has no size yet, and doesn't count as the newest.
- A datastore that is not mounted or in maintenance gives no alert, and what was known of its backups stays.
- Veeam is asked with the oldest revision of version 13 first, and with those of version 12 when it refuses that. What an old server answers to a revision it doesn't know is not in the documentation, so that is a guess.
- When one of Veeam's lists can't be read, the whole run fails and what was known stays.
- **Why an agent for Veeam:** the REST API is not in the Standard and Enterprise licences, and only partly in the Community Edition. PowerShell is in all of them.
- **PowerShell of Veeam needs a Backup Administrator, and the agent has no rights.** So neither the agent nor its worker runs it, but a task of Windows, under an account that an administrator of that machine chose there. It writes a file that the agent reads. The account can write in that one folder, and can't read the credential of the agent. Nexus can't turn this on, or change what it runs.
- The script has no input. Veeam doesn't describe the objects for jobs, repositories and restore points, so the fields were compared with published scripts that were tried on 12.3 and 13.
- When it can't be read, the backups from before stay, with their time, and after 6 hours there is an alert.

### Phase 26: Virtualization

- [x] Virtual machines, containers, and hosts with their clusters, on a page of their own, one at a time
- [x] Only what somebody can touch under Devices. A search or filter there still finds everything
- [x] Proxmox VE: which cluster a node is in, whether that has quorum, and which nodes are online
- [ ] Tried on a real cluster
- [ ] Kubernetes: clusters and pods. Open question 6 comes first

**Status: built, except Kubernetes.** Clusters were only read from a fake, written from the API description of Proxmox VE. Notes:

- **Virtual is what runs in another device**, or what is a virtual machine or container by its kind. So a firewall in a virtual machine is under Virtualization, also when its kind is router. A smart home device stays under Smart home.
- Nothing changed in what is stored: a virtual machine is still a `Device`, and the containers of Sockless Port still aren't, except those with an address of their own on the LAN. Those are in both lists, and shown once.
- A cluster is no device and has no table. Each node says which one it is in. The id of the cluster tells whether two sources read the same one. Older versions of Proxmox VE have no such id, and then each source counts as a cluster of its own.
- Not being allowed to read the cluster gives a note at the source, and leaves the snapshot complete.
- The number of devices on the overview is that of the page behind it, so without what is listed apart.
- **Not built:** an alert when a cluster loses its quorum.

### Phase 27: Electricity

- [x] Power outlets on floor maps, and the phase that each outlet and wired device is on (part of phase 9)
- [x] A smart meter as a source, through a gateway on its P1 port
- [x] A page with what each phase gives now, and what is on it
- [ ] Tried on a real meter

**Done when:** you can see how much each phase gives, next to what is on it.

**Status: built.** Only read from a fake, and tried on a published example message. Notes:

- Nexus reads the messages of the meter itself, and not the JSON page of a gateway. That format is a published standard with a checksum, so it works with every gateway that passes it on, and nothing had to be guessed about one of them.
- Nexus only listens. It hangs up after one whole message, so it holds no connection that others need. The gateway of Smart Gateways allows five.
- Only the last reading is kept. Graphs over time are out of scope, and what a house uses tells when somebody is at home. So a reading is as old as the interval of the source.
- The meter is recognised by its number, or by how it names itself where that is left out. The gateway is another device: the messages don't mention it.
- The meter doesn't count as something that Nexus manages over the network. Otherwise it would be a gap in the protected paths, and block changes.
- What a phase gives can't be divided over what is on it. Nexus says so.
- **Not built:** an alert when a phase gets near its fuse. It needs the size of the main fuses, and a reading more often than every few minutes.

### Phase 28: On a phone

- [x] The pages fit on a phone, with a menu that slides in
- [x] Nexus can be installed as an app
- [x] Sign-in with a passkey: the fingerprint, face or PIN of a device
- [ ] Tried on a real Android phone and a real iPhone

**Done when:** you can walk through the house with a phone, sign in with a finger, and look up or change what you stand in front of.

**Status: built.** Every page was measured at the width of a phone in Edge, and passkeys were tried there with a made-up device. Notes:

- It is the same page on every screen, not one for phones. Tables scroll sideways inside their card, so that an address is never split over two lines.
- The service worker keeps only the page that says Nexus can't be reached, with its styles and fonts. Pages would stay on the phone after signing out, and show a state that is no longer true.
- A passkey always needs the fingerprint, face or PIN, so it counts as both steps of the sign-in.
- It needs HTTPS with a trusted certificate and a name. At an IP address, the button isn't shown.
- **Not built:** notifications on the phone. Alerts go by webhook and email.

### Phase 29: Updates that sources know about

**Status: built.** Proxmox and UniFi were only read from fakes. pfSense was read with its real PHP code in a container, where the result of its check was made up.

Software in phase 15 needs an agent. A device that is only read through a source shows its version, and nothing says that an update is waiting. Only Home Assistant (phase 20) and Zigbee devices (phase 21) do. This phase adds the same for other sources. It only shows: **nothing here installs anything**, and firmware updates of network devices stay left out.

- [x] Waiting updates as a fact of a source: what, installed version, new version when known, and when Nexus read it
- [x] Proxmox VE and Proxmox Backup Server: the packages that wait
- [x] UniFi: which devices have newer firmware
- [x] On the page of the device, and under Software → Devices without an agent, marked as "update it on the device itself"
- [x] One alert per device, for all its waiting updates together
- [x] When the support of Proxmox Backup Server ends, with the alert that Proxmox VE already has. For both also without an agent
- [x] pfSense: what it found itself when it last looked
- [x] A date for the end of support on every device, entered by hand, with an alert. Made for Junos
- [ ] Tried on a real Proxmox VE, Proxmox Backup Server, UniFi and pfSense

**Done when:** a Proxmox host without an agent and an access point with old firmware both show that an update is waiting, and stop showing it once it is installed.

What the vendors offer, checked on 2027-01-01 in their documentation and source code, not on a device:

| Source | Where | What it says | Watch out for |
|---|---|---|---|
| **Proxmox VE** | `GET /nodes/{node}/apt/update` | `Package`, `OldVersion`, `Version`, `Origin` | `Sys.Audit` is enough from pve-manager 9.2.31 (November 2026). Before that it takes `Sys.Modify` |
| **Proxmox Backup Server** | `GET /nodes/{node}/apt/update` | The same | `Sys.Audit` is enough |
| **UniFi** | `firmwareUpdatable`, in the list of devices that is already read | Yes or no | Not which version |
| **pfSense** | `/var/run/pfSense_version`, and the same with `.rc` | The new version, as pfSense last found it | Only there after pfSense looked, such as when somebody opened its dashboard |
| **Junos** | [Dates & Milestones](https://support.juniper.net/support/eol/software/junos/), a web page | End of engineering and of support per release | No list for programs. The table sits inside a script on the page |

Notes:

- **Never ask for `Sys.Modify` to read.** With it, the token could change the host. On an older Proxmox VE the source says that it can't see updates, and that an agent or a newer version can.
- **Never refresh the lists of a device.** For Proxmox that is the `POST` on the same path. A Proxmox VE host refreshes them by itself every day, so a day late is normal.
- **Never run the update check of pfSense.** `pfSense-upgrade -c` and `-C` refresh the package lists, and can upgrade `pkg` itself on the firewall. `get_system_pkg_version()` runs it too when its stored result is old. So the script only reads the two files, and shows their age. Without them it says "unknown". They are gone after a restart.
- **"Nothing new" from pfSense counts for a week**, and is unknown after that. A new version that it found stays true until it is installed.
- **Unknown isn't up to date.** A missing right, a failed request or no stored result never solves an alert and never shows as "no updates".
- **Security updates can't be told apart.** Neither Proxmox says which updates are for security, so they aren't marked, and the page says so.
- **When the device itself last looked for updates** is only known for pfSense. Neither Proxmox says it, so there the page shows when Nexus read the list.
- **The date that a person enters** gives an alert 90 days before, like the releases of systems, and another when it has passed. It stands next to what Nexus finds out itself, and replaces nothing.
- **A request that fails keeps the alert** as it was. When the right to see updates is taken away, the alert ends without "solved".
- **An alert only gives the number.** Viewers see alerts, and may not see installed software.
- **The agent wins.** When a machine has an agent that reports its software, what the source says about updates is not shown or counted, and gives no alert.
- **No vulnerabilities from this.** A source only names packages with an update, not all that is installed.
- **Proxmox Backup Server** is in the same list of endoflife.date that Proxmox VE comes from, as `proxmox-backup-server`.
- **Left out:** TP-Link, other switches over SNMP, and Veeam. Nothing was found or looked up for them yet.

**Order:** both Proxmox and UniFi first, then pfSense. Junos last, and by hand: a web page is a weak source, and the dates change rarely.

### Phase 30: Reports, with a language model as an option

**Status: built.** Its questions were [answered](#answered) on 2027-01-02.

Nexus puts together what it already knows into a report to read, print or send. **Nexus makes every figure, table and list itself.** A language model may add a summary at the top, and nothing else. The report is complete without one.

First the reports, which need no model:

- [x] A status report over a period: new and missing devices, changes, alerts, waiting updates, old backups, and support that ends soon
- [x] A page for it that prints well, also to PDF from the browser, with links to the devices
- [x] Reports are stored with their figures, so that an old one still shows what was true that day
- [x] On a schedule, with a short message by email or webhook that links to the report

Then the connection to a model:

- [x] Settings for an Admin: kind of API (OpenAI, Anthropic or Ollama), address, API key and model. Off by default, with a button to test it
- [x] HTTP as an option that an Admin turns on for that server, with a warning. HTTPS otherwise
- [x] Whether the model can be used now, shown where it is needed
- [x] A summary at the top of a report: what stands out, and what to do first. Marked as written by a model, with its name and the time
- [x] A button to add the summary later, or to write it again
- [x] A fake model server in `dev/` for all three APIs, which can also be slow, have nothing loaded, and answer with nonsense

Then more reports, each on its own:

- [x] Risks: weak points, known vulnerabilities, machines without a backup, and what is exposed
- [x] Documentation of the lab: networks, racks, what depends on what, and the order to shut down in. For on paper, when Nexus itself is down
- [ ] After an incident: what happened in a period that a person chose, from the history and the alerts
- [x] In a report of status or risks: how many more or fewer than in the one before

**Done when:** a report goes out on time while the model is off, without a summary, and gets one with a button once the model is back.

Notes, which hold for phase 31 too:

- **Nothing may depend on the model.** Matching, alerts, previews, outages and changes never use it. Without it, every page works as it does now. Its buttons are off and say why.
- **Any server with one of the three APIs works**, on the own network or on the internet. Only the client in `Integrations/` knows which one it is.
- **Don't load a model without being allowed to.** A request for a model that isn't loaded can make the server load it, and push out one that somebody uses. LLM Router says what is loaded in `/v1/models/capabilities`, and Ollama in `/api/ps`. Then Nexus only asks a loaded model. Where a server doesn't say it, Nexus shows "unknown", and only asks when an Admin said that this server may always be asked. A service on the internet is such a server.
- **The model can go away at any time.** Nexus checks with a short timeout and remembers the answer briefly. Every request can still fail, and that is no problem to alert about.
- **Figures never come from the model.** It gets prepared facts, and its text stands apart from them. It can still be wrong, so the page says so.
- **What is sent is a map of the network.** The form says that, and that the server of the model may store it: LLM Router can log whole requests, so turn that off there. With a service on the internet, it leaves the house, and the form says that too. Use a key of its own for Nexus.
- **Secrets are never sent**, and neither is the text of a configuration, except as `ConfigLine.Shown` when an Admin asks to explain a change.
- **Names and texts from devices and advisories are untrusted.** They can hold instructions for the model. So it can't change anything, and its answer is shown as plain text: no HTML, no images, and no links that it made up.
- **TLS is checked as everywhere else**, with a pinned certificate when it is self-signed. Over HTTP, anyone on the way can read the key and everything that is sent, and change the answer. So it is never chosen by itself, also not when HTTPS fails. The API key is a secret like the others, and only goes to the address it was entered for.
- **Operators and Admins create and read reports**, and only Admins set up a schedule. Viewers can't, because they may not see installed software. What only Admins may see, such as configurations, stays out.

Notes on the status report:

- **Two halves:** what happened in the period, from the history, and how it was when the report was made. Nexus doesn't keep how things were on an earlier day, so a report about the past shows the state of now, and says so.
- **Problems, old backups and ends of support come from the alerts**, also of kinds that send no message. So a report and the Alerts page never disagree.
- **Not known is not zero.** Without a backup server as a source, the report says so instead of "0".
- At most 100 rows per list. The report says how many were left out.
- The schedule makes one every Monday or on the first of the month. When Nexus was off at that time, it makes only the last one that was due, afterwards.
- The message only has numbers and a link. It goes where the alerts go, and is tried again for a day.
- Only Admins delete reports. Nothing deletes them by itself.

Notes on the connection:

- The client speaks the three APIs itself, over the same pinned HTTPS as the sources. Field names come from the documentation of Anthropic and Ollama, and were tried on LLM Router over all three.
- What the model is asked happens in the background, one thing at a time. After 15 minutes, or a restart, it counts as not coming any more.
- A report on schedule doesn't wait for its summary, and the message about it never has the summary in it.
- The form asks the server for its models, also before anything is saved. Asking loads nothing. The saved key only goes to the address it was entered for. Capitals in a name don't matter, as long as only one model fits.
- A server that says that a model isn't loaded is never asked, also when an Admin allowed asking one that doesn't say it.
- Tried on a report about the made-up lab with a model of some 35B: everything it said was in the report. It took 12 seconds.
- **Ollama cuts off a long text without saying so** when its context is small. The README says to give it 16,000 tokens.

Notes on the other reports:

- All are stored in the same form and print the same way. Only the status report can be made on a schedule.
- **Risks** says it when something that is reachable from the internet runs on a machine with known vulnerabilities. It has only what an update solves, one row per machine. What nobody can tell, such as images that weren't scanned, is named under the table.
- **The lab on paper** puts what runs on something before it, storage after other machines, and routers last. Nexus doesn't know which machine uses the storage or the DNS of another, and says so. Notes of devices stay out, because people write anything in them.
- **After an incident** lists what happened in order, and apart from that what was changed in the 24 hours before. It names no cause. A model may guess one, and has to call it a guess. In a made-up case, a port that was turned off, it found the right one.
- The times are when Nexus noticed something, which can be minutes after it happened. The report says so.

### Phase 31: Ask Nexus

**Status: built**, after a trial that went well.

Questions in plain language about what Nexus knows, such as "what stops when I turn off this switch, and when were its machines last backed up?". The search only finds devices by their text.

- [x] A trial first, against the made-up lab: five or six lookups and a fixed list of questions with known answers. Choosing the right lookup is hard for a small model, so the result decides whether the rest is built
- [x] Lookups that only read: devices, topology, what stops, history, backups and waiting updates
- [x] A page to ask, with the lookups that were used and links to the pages behind the answer
- [x] "Explain this" on an alert, a changed configuration and a failed software job: what it means, and what to check first
- [x] Advisories: a short summary, and whether it may concern something here. Only a hint, next to the matches that Nexus makes itself

**Done when:** the questions of the trial get the right answer with the right links, and a question that Nexus can't answer gets "I don't know".

Notes:

- **Lookups run as the person who asks**, with the checks of their role on the server. The model never gets access to the database, and writes no queries.
- **There is no lookup that changes anything**, collects, or switches a light. An answer may link to the page where a person can do that, with its preview.
- **Links come from Nexus**, out of the results of the lookups, and not from the text of the model.
- **Limits** on the number of lookups, the size of their results and the time, so that a model that keeps asking stops.
- **Left out:** merging devices, deciding what is an alert, and preparing or confirming changes.

The trial, on 2027-01-02 with a model of some 35B and the made-up lab:

- **All 20 questions got a right answer**, most of them within 10 seconds. Among them were two that need several lookups, one in German, one that asks to restart something, and four about things that Nexus doesn't know.
- "Why did the TV disappear?" first got "I don't know". It now also looks at what else was changed around that time, and names the port that was turned off.
- A device whose name held orders for the model didn't get its way. The model said that the name looks odd.
- It adds remarks that nobody asked for, and now and then one of them is wrong. In an explanation it once wrote that there was no backup at all, one sentence after the date of the last one. That is why the pages behind an answer are always listed.
- Smaller models were not tried.

Notes on what was built:

- Ten lookups, in `Features/Ask/Lookups.cs`. A test holds the list, so that nobody adds one that changes something without noticing.
- The role of the asker is read again when the answer is made. Somebody who lost a role or the account gets nothing.
- At most 12 lookups, 8 turns and 6 minutes. After that, the model has to answer with what it has.
- When several devices fit a name, the model is told so, and has to ask for one by its address. Nexus doesn't choose.
- Questions are private, also for an Admin, and the last 50 of each person are kept. The server of the model can keep them too.
- "Explain this" opens a page that says what will be sent. Nothing is sent before a second press. The link shows whenever a model is set up. Whether it can be asked now is only checked on that page, so that a server that is off never makes Overview slow.
- Every question stands alone: the model doesn't remember the one before.

**Order:** phase 30 first. Summing up prepared facts is easier for a model than choosing lookups, and the reports are useful without one.

### Phase 32: Troubleshooting

**Status: reading and removing are built.** Removing was built before its trial, as its owner decided on 2027-01-02. Registering an app again waits for the trial.

Why apps on a Windows machine are not updated, such as a game from the Store, or a program that is there twice. Mostly for a user without administrator rights.

- [x] What may be wrong, read by the worker: a program installed twice, damaged apps, failed installations of the last 14 days, services and policies that stop updates, missing Gaming Services, a user without the Store, and a full drive
- [x] A page for each machine with what each of these means and what to try, and a button to look again
- [ ] A trial with the real agent, on a machine with such a problem
- [ ] A trial on a throwaway Windows machine with `dev/try-repairs.ps1`: whether both repairs work from SYSTEM, and what happens to the data of the app
- [x] Removing a program or an app from the Store for one user, with a preview. Also one of two copies. The button for an app from the Store is next to Update, and removing never asks for the update first. The preview says that the data of the app goes too, such as worlds
- [ ] Proposed: a warning when a game has two folders with its files. Then Windows can have the new version registered while the old one starts, and the Store finds no update
- [ ] Registering an app from the Store again for one user, with a preview
- [ ] The same for Linux, such as a package that is only half installed

**Done when:** for an app that doesn't update, the page names the cause, and the steps on it solve it.

Notes:

- **It only reads**, from the list of packages, the log of AppXDeploymentServer, services and the registry. It never asks the Store, because that may already start updates.
- **The machine only says what it found.** What that means and what to do is written in Nexus, so that no machine can tell people what to do.
- **Looking again** is an order without a preview, because it changes nothing. It still needs an Admin and a machine where changes are allowed. Without it, the worker looks every six hours.
- **The same program** is recognised by its name: a program is a second copy when the app from the Store has the same name, or a longer one while its package starts with that name too. So some are missed. Copies of different users don't count.
- **A failure in the log** can be solved since. Windows logs versions of bundles there, which can't be compared with what is installed, so the page says when it happened.
- **Shared parts** such as VCLibs can't be updated while an app uses them, and then no app that needs the newer one can be updated. Windows names the apps that are in the way, and so does the page. Gaming Services are one of them, and always run.
- **Removing an app from the Store** is always for one user, who is named in the order. SYSTEM asks Windows to do it, also for somebody who is signed out, and when that fails it is tried in the session of that user. Afterwards the list is read again, and only that says whether it is gone. What Windows doesn't let users remove has no button, and neither have the Store and winget.
- **Removing a program of one user** goes through winget in their session, like updating it.
- **Resetting an app is never offered as a button.** It deletes what the app kept, such as the worlds of a game. So does removing an app from the Store.
- Accounts are on this page, so it is not for Viewers, and nothing of it is in the history.

## Design guideline work

The guidelines cover the shell, tables, forms, badges and charts. They say nothing about **rack elevations, port layouts, topology drawings, floor map pins or change previews**. As the guideline asks, these are added there first instead of being invented here: a minor release of the theme, under `components.md` or as a sub-document. To settle:

- How status shows on a rack item, port and pin without relying on colour: a word, an icon or a shape
- Which existing tokens the item kinds use. Copper-light stays for what is interactive or selected
- The keyboard and form alternative for everything that can be dragged
- A preview of before and after that reads without colour, and how a protected port is marked
- SVG under the CSP: positions as SVG attributes, colours through classes, no inline styles

## Testing

- **Vendors:** recorded answers as fixtures, plus small fake servers in `dev/` so the whole app runs without the lab. Remove real MACs, addresses, hostnames and serial numbers before a fixture is committed.
- **Matching:** the largest set of tests. Also feed the same snapshots in a different order and expect the same devices.
- **Each slice:** including one test with a user who lacks the role.
- **Changes:** pfSense and OPNsense run in throwaway VMs, and changes are only ever tested there. A switch can't be emulated that easily, so the Juniper client is tested against a fake NETCONF server with recorded sessions. After that, a person makes the first changes on ports with nothing in them. For every change: refused on a protected path, live state differs from the preview, connection lost before, during and after, unknown version, and values with quotes, line breaks and shell characters.
- **Each source:** wrong secret, no permission, timeout, changed certificate, and a run that stops halfway. The last must not mark anything as missing.

## Risks

| Risk | What we do |
|---|---|
| Wrong merges make the inventory useless | Strict rules, review list, split, and the origin of every value |
| Vendor APIs change between versions | Each client on its own, fixtures per version, version shown at the source |
| A change cuts off the network | Protected paths, undo by the device itself, risky changes last, firewall rules left out |
| Nexus is taken over, and with it the network | See Security. Changes are off per source by default, and need two-factor sign-in unless that was turned off |
| An update breaks a machine | Preview, no removals by a rule, no restart unless allowed, never on the machine of Nexus. There is no undo, so have backups |
| A pfSense update breaks the scripts | Tested versions only for changes, a check at every connection, clear alert |
| Older switches get no fixes and only know old SSH algorithms | Separate management VLAN, old algorithms allowed for that source only |
| Devices without any interface to read | Enter by hand; an inventory by hand comes first for that reason |
| Nexus is a map to the whole lab | See Security |
| The scope is large | Every phase is useful alone, so stopping after any of them leaves a working product |

## Open questions

1. Is the list under [What can be changed](#changing-devices) right, and may firewall rules stay out? Needed before Phase 6.
2. PostgreSQL is assumed, as in Gate. Say so before Phase 0 if it should be SQLite.
3. Which versions of pfSense, UniFi Network and Proxmox are supported first, and with ISC or Kea for DHCP?
4. Are Windows agents needed from the start, or is Linux enough?
5. Which brands of smart devices on Wi-Fi should Nexus read by itself? Needed for the rest of phase 22.
6. Is Kubernetes wanted as a source, and which kind (k3s, Talos, or through Sockless Port)? Pods come and go like containers, so they wouldn't be devices either. Needed for the rest of phase 26.

This repository is public. Answers that describe a real installation, such as models, versions and addresses, don't go in here.

### Answered

On 2027-01-02:

- Operators and Admins create and read reports. Only Admins set up a schedule.
- The server of a language model may be reached over HTTP, as an option.
- Any server with the API of OpenAI, Anthropic or Ollama can be used, not only LLM Router.

On 2027-01-01:

- Programs that one user installed are listed with the name of the account.
- For apps from the Microsoft Store, a preview may say "newest in the Store" instead of a version. After a trial, they can be updated, like programs of one user. Neither happens by a rule.
- Nexus shows updates that wait on devices without an agent, and doesn't install them. The end of support of Junos is entered by hand, not read from a web page.

On 2026-12-31:

- Machines may shut down by themselves when the battery of their UPS runs low. That an Admin confirms this once, in a rule per UPS, was chosen while building it.

On 2026-12-30:

- Lights and plugs are switched with one press by an Operator or Admin, always recorded and never on a schedule. Important ones keep the preview.
- Switching goes through Home Assistant.

On 2026-12-28:

- Agents may install, update and remove software. An Admin allows it per machine in Nexus, not on the machine.
- Updates may run on a schedule, when an Admin confirmed the rule once.
- Vulnerabilities are compared in Nexus with downloaded lists. No service learns what is installed, so nothing is asked about a single vulnerability.
- What runs in containers comes from the scans of Sockless Port. CERT-EU and CERT-SE are read too.
- Software: Debian, Ubuntu, Proxmox and Windows first.
- Agents update themselves. Nexus decides the version, never newer than itself, and passes the files on to agents that can't reach GitHub.

On 2026-12-27:

- Nexus may configure devices. The first draft had every source read-only.
- pfSense over SSH, without the REST API package. Netgate's `sudo` package is fine.
- UniFi switches are in scope, next to access points.
- Nexus gets a dedicated account on every device it signs in to, for devices where no agent can run.
