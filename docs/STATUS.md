# Where the project stands

Last updated: 2027-01-02. Read this first when picking the work up again, and update it at the end of a session.

## Done

- The plan: [plan.md](plan.md)
- Phase 0: first setup, sign-in with optional two-factor, three roles, users, audit log, the shell from the guideline, the container with Compose, and CI
- Phase 1: devices, interfaces, networks and locations by hand, CSV import and export
- Phase 2: sources, collection, matching, review list, merge and split, and Proxmox
- Phase 3: pfSense over SSH, network pages with free addresses and conflicts, manufacturer names, phones listed apart
- Phase 4: Juniper EX over NETCONF, UniFi, and ports with VLANs and power, also entered by hand
- Added to phase 4 after the first release: UniFi switches say over SNMP what is on which port, and the VLANs of ports
- Added to phase 4 as well: TP-Link Easy Smart switches through their web page, and any other switch over SNMPv3
- Phase 5: what is plugged in where, port layouts, topology page and protected paths
- Added to phase 5 after the first release: the topology as a map, and buttons to switch between map, tree and table
- Phase 6: changing devices with preview, confirmation, read-back and undo: pfSense reservations, and description, state and VLANs of Juniper ports
- Phase 7: restart and power-cycle through UniFi, start, shut down, name and tag in Proxmox, add VLANs, and a guided list for a new VLAN. Not the firewall part of it
- Phase 8: racks with a drawing to drag in, patch panels, cables, power, and labels with QR codes
- Added to phase 8 after release 2026.12.15: things side by side in a rack, on a shelf, or on top of something else
- Phase 9: floor maps with pins for devices, racks and outlets, layers, and a list of what has no place yet
- Phase 10: the agent for Linux, Windows and containers, with a scan of its own network
- Added to phase 10 after the first release: agents update themselves to the version of Nexus, from GitHub or through Nexus
- Phase 11: history, new devices to confirm, alerts by webhook and email, and an overview of what needs attention
- Phase 12, except the template in Port: a read-only API for other programs, OpenID Connect sign-in, and sites from Sockless Gate and containers from Sockless Port, brought together under Exposures
- Added to phase 12 after release 2026.12.6: the exposures as a map, with buttons to switch between map, table and container hosts
- Phase 14: networks and VLANs filled in by the sources, address plans, reserved addresses, and DHCP pools of pfSense
- Added to phase 4 after the first trial: the devices behind the ports of a Juniper switch
- Release 2026.12.4, the first with a signed agent. It has updates of agents, SNMP for UniFi and other switches, TP-Link Easy Smart, address plans, exposures and the devices behind Juniper ports in it
- Release 2026.12.5, with all of phase 15 so far. It is the first one that agents can update themselves to
- Phase 15: software on machines with an agent: inventory, install, update, remove, updates of Windows, rules that update at night, and known vulnerabilities
- Added to phase 15: severities from NVD, scans of container images from Sockless Port, and advisories of CERT-EU and CERT-SE
- Added after release 2026.12.5: the password is asked in a dialog, and only when it wasn't entered in the last 30 minutes
- Added after release 2026.12.5: software of several machines at once, with one page for all previews, and updates by program
- Added after release 2026.12.5: `NEXUS_CHANGES_NEED_TWO_FACTOR=false` allows changes by an Admin without two-factor sign-in
- Added after release 2026.12.6: what a machine says while it installs updates, live on the page; the updates of Windows go on when winget doesn't work; and devices with the same name can be told apart under Protected paths
- Added after release 2026.12.6: a newer release of Debian, Ubuntu or Proxmox VE is shown, and an alert comes 90 days before the support of a release ends
- Added after release 2026.12.6: buttons to copy the commands that install an agent, the token of a program and the public key of a source
- Phase 16: what stops when a device goes down, an order to shut down in, a list of weak points, and the same in the preview of a change
- Release 2026.12.6, with phase 16 and the three points above it in it
- Phase 17: a copy of the configuration of pfSense and Juniper every day, with what changed.
- Phase 18: shut down machines with an agent, and wake devices over the network through one. Agents need release 2026.12.9 for it too
- Added to phase 11: virtual machines show whether they are running, and Nexus learns which machines come and go, so that a workstation that is off at night gives no alert.
- Phase 19: QNAP NAS over SNMPv3, with ports and disks. After release 2026.12.9 also the health of disks, RAID groups, volumes, fans and power supplies, with alerts
- Phase 20: how Home Assistant itself is doing, with alerts for waiting updates and problems. After release 2026.12.9
- Phase 21: Zigbee devices from Zigbee2MQTT and the radios of SLZB coordinators, with a page of their own and alerts, a button to ask which router each device goes through, and the Matter devices that use Thread, from Home Assistant. After release 2026.12.9
- Release 2026.12.7, with phase 17. Release 2026.12.8, with live software updates, newer releases of systems and the exposures as a map
- Release 2026.12.9, with phase 18, machines that come and go, the copy buttons and the inventory of phase 19
- Release 2026.12.10, with the health of a NAS (phase 19), Home Assistant (phase 20), and Zigbee and Thread (phase 21)
- Release 2026.12.11, with phase 22 so far and more patience with slow tables over SNMP
- Phase 22, except reading devices on Wi-Fi: kinds for smart plugs, lights, sensors and more, types of your own, a page for the smart home, and lights and plugs switched through Home Assistant. After release 2026.12.10
- Added to phase 9 after release 2026.12.11: floor maps with many pins stay readable, with groups, a layer for the smart home, searching, and buttons to switch between map, list and what isn't placed
- Added to phase 9 as well: rooms drawn on a floor map, which fill in the location of what is placed in them
- Added to phase 9 after release 2026.12.14: power outlets added on the map itself, with the phase that they are on. What is plugged in follows its outlet, what is wired gets its own, and devices can be filtered by phase
- Phase 23, reading only: servers with IPMI over Redfish, with fans, power supplies, sensors, disks and alerts. After release 2026.12.11
- Added to phase 23: computers with Intel AMT, over HTTPS or, when an Admin allows it for that source, HTTP. An Admin can turn them on or off, or reset them, with a preview
- Release 2026.12.12, with readable floor maps, rooms, and phase 23: servers over Redfish and computers with Intel AMT
- Added to phase 23: servers turned on or off, or reset, through their BMC. After release 2026.12.12
- Added to phase 12 after release 2026.12.12: a container on a macvlan is a device, and stays the same one with another MAC address. It needs a Port that tells the MAC addresses
- Fixed in phase 3 after release 2026.12.12: who had an address before is no longer shown as a conflict on the network page
- Phase 24: a UPS that is connected to a machine with an agent, through NUT or Eaton UPS Companion, with alerts. After release 2026.12.12. Agents need the release after that too
- Added to phase 24: all UPSs side by side, which machine reads each, how long the battery lasts on the page of what stops, and machines that shut down when it runs low, under a rule that an Admin confirmed
- Fixed in phase 24: a UPS that NUT repeats under a second name on the same machine is one device. After release 2026.12.13, in the agent
- Phase 25: backups of machines, from Proxmox Backup Server and Veeam, with a page of their own and alerts. Veeam also through an agent on the backup server, for licences without its REST API. After release 2026.12.13
- An agent that can't read a part of its machine now says so in its report, and no longer stays silent. After release 2026.12.12
- Added to phase 5 after release 2026.12.14: the topology starts at the internet, also when the firewall is a virtual machine, and has a map of networks and VLANs. pfSense has to be read once more for it
- Phase 26, except Kubernetes: virtual machines, containers, hosts and clusters under Virtualization, and only physical devices under Devices. After release 2026.12.14
- Phase 27: a smart meter through a gateway on its P1 port, and a page with what each phase gives and what is on it. After release 2026.12.14
- Phase 28: pages that fit on a phone, Nexus as an app, and sign-in with a passkey. After release 2026.12.17
- Release 2026.12.13, with servers through their BMC, containers on a macvlan, and phase 24: UPSs
- Release 2026.12.14, with phase 25: backups of machines
- Release 2026.12.15, with phases 26 and 27, power outlets and phases on floor maps, and the topology from the internet
- Added to phase 8 after release 2026.12.16: the real height of what stands on a shelf, in millimetres
- Release 2026.12.16, with things side by side in a rack, on a shelf, or on top of something else
- Release 2026.12.17, with the real height of what stands on a shelf
- Release 2027.1.1, with phase 28: Nexus on a phone, as an app, and passkeys
- Added to phase 22 after release 2027.1.1: more icons for types of your own, such as a tablet, washing machine, robot vacuum and heat pump
- Added to phase 5 after release 2027.1.1: a port of a switch can be marked as the one to the internet, and what is behind it is no longer added as devices
- Added to phase 3 after release 2027.1.1: devices that are only seen on the network, or only reserved in DHCP, say whether they are online and when they were last seen. Each address says its network, its VLAN and whether it is in use
- Phase 29: updates that wait on devices without an agent, from Proxmox VE, Proxmox Backup Server, UniFi and pfSense, when the support of both Proxmox ends, and a date for that on every other device. After release 2027.1.1
- Added to phase 15 after release 2027.1.2: apps from the Microsoft Store, such as Minecraft, are listed, and updated after a preview. Agents need the release after that too
- Added to phase 15 after release 2027.1.2: programs on Windows that one user installed for themselves are listed with the account, and updated in the session of that user after a preview. Agents need the release after that too
- Release 2027.1.2, with phase 29, the port to the internet, whether devices that are only seen or reserved are online, and more icons
- Release 2027.1.3, with apps from the Microsoft Store and programs of one user on Windows, listed and updated
- Phase 30, the status report: what happened in a period and how it is now, to print or keep, also every week or month by itself with a message. After release 2027.1.3
- Added to phase 30: a language model over the API of OpenAI, Anthropic or Ollama, which writes a summary on top of a report. It is optional, and is never made to load a model. After release 2027.1.3
- Added to phase 30: reports on risks, the lab on paper and an incident, and the difference with the report before. After release 2027.1.3
- Phase 31: Ask Nexus, with lookups that only read, and "Explain this" on problems, failed software jobs, advisories and changed configurations. After release 2027.1.3
- Release 2027.1.4, with reports, a language model for summaries and explanations, and Ask Nexus
- Fixed after release 2027.1.4: the language model is chosen from what the server has, capitals in its name don't matter, and Save works after a failed test or a refused delete. Before, it did the test or the delete again
- Phase 32, reading only: what keeps apps on Windows from being updated, such as a program installed twice or missing Gaming Services, with what to try. After release 2027.1.4. Agents need the release after that too
- Release 2027.1.5, with Troubleshooting on Windows and the choice of a language model
- Fixed in phase 15: a web app that a browser installed is no longer taken for the program with the same name, and gets no update. After release 2027.1.5, in the agent
- Added to phase 32: which open apps are in the way of an update. After release 2027.1.5, in the agent
- Added to phase 32: removing an app from the Store or a program for one user, after a preview. After release 2027.1.5. Agents need the release after that too
- Fixed in phase 3: when pfSense refuses a script at once, for example because sudo is missing, Nexus always says why. Sometimes it gave an error without an explanation. After release 2027.1.5
- Release 2027.1.6, with removing an app for one user, the apps that are in the way of an update, and fixes for web apps and pfSense
- Phase 13, except for the trial: the first release (2026.12.1), release workflow, backup and restore, README with setup per vendor, and a security review

The security review looked at role checks, secrets, certificates and host keys, commands and scripts, what agents and devices send, uploads, CSV, logs, the containers and known problems in packages. It found one thing: on Windows, any local user could prepare the folder for the agent's credential and read it later. It is in Program Files now.

## Next

1. The trial against the real lab, by its owner: read only at first. Started, with a Juniper switch
2. OPNsense, and the template for Nexus in Port. Later perhaps the port forwards of pfSense under Exposures
3. Update Gate (2027.1.1), Port (2027.1.0) and Nexus (2027.1.6) where they run, and add Gate and Port as sources. That also tries Exposures and the scans of container images for the first time
4. Watch one older agent, from 2026.12.4 on, update itself to 2027.1.6
5. Software on a throwaway Windows machine, before allowing changes on a real one. Then a Debian VM with a snapshot
6. Look at the health of a real NAS, and compare the words it uses for RAID groups and volumes with those that Nexus knows
7. Add Home Assistant as a source, a test instance first, and merge it with its virtual machine
8. Add Zigbee2MQTT and the SLZB coordinator as sources, and merge the two coordinators
9. Allow changes on the test instance of Home Assistant, choose one lamp, and switch it
10. The rest of phase 22: reading smart devices on Wi-Fi. Open question 5 in the plan comes first
11. Turn a server and a computer that nobody needs on and off, through the BMC and through Intel AMT
12. Add Proxmox Backup Server as a source, compare its list with what is really there, and merge it with its machine
13. Add the smart meter as a source, and compare its phases with what the meter itself shows
14. Install Nexus on a phone, add a passkey there, and sign in with it. It needs HTTPS with a trusted certificate
15. Compare the waiting updates of a real Proxmox VE, Proxmox Backup Server, UniFi and pfSense with what they show themselves, and enter when the support of the switches ends
16. On the throwaway Windows machine of the trials, with the agent of 2027.1.3 or later: update an app from the Store and a program of one user, closed and open, and watch that no window appears
17. Ask Nexus real questions about the real lab, and compare the answers with the pages below them
18. Look at Troubleshooting for a real Windows machine with such a problem, and see whether the steps help
19. Run `dev/try-repairs.ps1` on the throwaway Windows machine, with everything closed and again with it open. Then correct removing by what it says, and build registering an app again

## Not proven yet

- Nexus behind Sockless Gate, with TLS and a hostname of its own
- The language model: tried over all three APIs of LLM Router with one model, and only about the made-up lab. Not with a real Ollama, a service on the internet, or a smaller model
- On one Windows computer, the test `Software_that_should_answer_and_does_not_is_a_problem` fails, also on older commits: a closed port doesn't answer in time there. It passes in CI
- Apart from reading a Juniper switch, the inventory of a QNAP NAS, a server over Redfish and a computer with Intel AMT, nothing was tried against a real device. "What each source gives" in the plan comes from documentation, and for UniFi from the published schema for Network 10.1.68
- Proxmox: the collector has only seen the fake in `dev/Sockless.Nexus.Fakes`
- Waiting updates from Proxmox VE, Proxmox Backup Server and UniFi: only read from the fakes. From pfSense: with files made for the test. Open: whether its dashboard leaves them as expected
- pfSense: the scripts run against its real PHP code in a container, but never on a real firewall. Open: `sudo` there, what can be read without it, and the undo timer
- OpenID Connect: only against the small provider in the tests, not against a real one
- Changes: only against the containers in `dev/`. Before using them for real, try a reservation on a pfSense VM and the description of an unused switch port
- pfSense: the undo timer and VLANs are not built. They need a throwaway pfSense VM to be proven on first
- pfSense newer than 2.7.2: changes are refused there, because its source is not published to test against
- UniFi: the collector has only seen a fake written from the schema. Its switches have only been read from `dev/fake-unifi-switch`, which follows recordings of real ones. Where UniFi Network has its SNMP settings differs per version
- Juniper: reading ports, VLANs, the forwarding table and LLDP works on a real switch. Which VLAN its own address is in was only read from the fake. Open too: that older EX switches announce confirmed commits over NETCONF
- TP-Link Easy Smart: only read from a fake, written from what other programs expect. Open: whether the pages of the real one look like that, with its newest software too
- Switches over SNMP: only read from net-snmp with made-up tables, not from a real switch
- QNAP: the inventory works on a real one. Its health was only read from net-snmp with made-up tables, and the tables for RAID groups, pools and volumes come from the MIB alone. Open: which words it uses for their state, and whether it has AES
- Slow answers over SNMP: after release 2026.12.10, Nexus waits up to 15 seconds for a table instead of 2, and says at which one a device stopped. Only tried with a made-up slow table. Open: whether that is why a real NAS stopped being read after the update to 2026.12.10
- Servers over Redfish: reading works on a real one. Turning one on or off was only tried against a fake. Open: whether Operator is enough for that everywhere, alerts for a part that fails, BMCs of other makers, which parts one leaves out without a licence, and whether its system id is the same as the one that the agent reads
- Intel AMT: reading works on a real one, over HTTP. HTTPS, and turning anything on or off, were only tried against a fake. Open: which rights the user really needs, whether its system id is the same as the one that the agent reads, and whether old firmware offers a TLS version that Nexus accepts
- After turning a computer off through AMT or its BMC, its agent gives the alert that it is silent. Only shutting down through the agent prevents that
- Home Assistant: only read from a fake, written from its source code. Open: whether a reverse proxy in front of it passes the WebSocket on
- Kinds of smart devices: only worked out from made-up answers of Zigbee2MQTT and Home Assistant. Look at a few real ones, such as a wall switch and a remote control
- Switching through Home Assistant: only against a fake. Open: how long real Zigbee and cloud devices take to say that they switched. After 8 seconds without that, Nexus switches them back
- Thread devices: only read from a fake, written from the source of Home Assistant and of its Matter client
- Zigbee2MQTT and SLZB: only read from fakes, written from the source of Zigbee2MQTT and of pysmlight. Open: what a box with two radios says about the one for Thread, and how long questioning a real network takes
- Proxmox Backup Server: only read from a fake. Open: how long a large datastore takes to list, because a request may take 30 seconds
- Veeam: only read from a fake. Open: what version 12 answers to a revision that it doesn't know, and how long thousands of objects take, because each is asked for its restore points
- Veeam through the agent: the script only ran against a stand-in module, in both kinds of PowerShell. Making the task with an account and password was never tried, because Windows asks for the password by hand. Open: whether connecting works from a task, whether version 13 trusts its own certificate there, how long many restore points take, and whether one that is being made already counts
- Smart meter: only read from a fake, and from a published example of a message. Open: whether the gateway passes on the messages unchanged, with their checksum, and how a meter without a number names itself
- Gate and Port: read from fakes, and once from answers that the real code of both wrote in its tests. Not from a running one
- Agent: it never ran on a physical server. The Windows service is only installed in the CI, against a stand-in for Nexus
- Updates of agents: tried on systemd in a container with made-up releases, not yet with a real one. On Windows only the CI does it. Agents of 2026.12.3 and older need one last update by hand
- Software on Linux: installing, removing and 35 updates at once worked on Debian 12 with systemd in a container, with the real agent. Never on Ubuntu, on Proxmox or on a real machine. Restarting was never tried
- Software on Windows: reading updates and the list of winget was tried. Installing an update, winget as SYSTEM, and restarting were not. The CI only checks that the worker runs and asks. On a real machine winget as SYSTEM failed with `0xC0000135`. The agent now gives it the folders it needs, which was only checked against the list of what winget loads
- Apps from the Microsoft Store: read on a real machine for one user. For all users, as SYSTEM, only in the CI. The trial script was only checked, never run
- Programs of one user on Windows: read as SYSTEM only in the CI, with a made-up program. Never with several users, or with an account of a domain or Entra
- Updating apps from the Store and programs of one user: both worked as SYSTEM in scripts on a throwaway machine. The agent does it in the same way, except that it starts winget without a task and without a window. That was only tried with the token of one's own account, and only listing. Open: an app from the Store that is open, and one that has nothing newer
- Troubleshooting on Windows: the log, services and policies were read on a real machine, without administrator rights. The state of the apps and who has them only in the CI. Open: whether it finds two copies of a real program, and whether the steps help
- Removing an app or a program for one user: only in the tests, where Windows is played, and the trial script only ran with stand-ins. Open: whether SYSTEM may remove an app for somebody else, whether others keep theirs, whether an app with a waiting update can be removed, and whether a window appears
- Several machines at once: only in the tests, and in a browser with made-up machines
- Machines that come and go: only in the tests. Look after a week whether the right ones show as "Away"
- Update rules: only in the tests, not through a night on a machine
- Releases of systems: the real lists were read. Whether Proxmox VE is recognised was only tried in the tests
- UPS: Eaton UPS Companion and NUT were read on real machines. A power cut, and leaving out a UPS that NUT repeats, only in the tests
- Shutting down with a UPS: only in the tests, where the worker and the UPS are played. No real machine was shut down by it
- The service of the agent on a real linux-arm64. Up to release 2026.12.12 the service failed with every TLS connection, because its user has no home. Fixed after that; `dev/try-linux-agent.sh` runs the real service in the CI, on x64
- Vulnerabilities: the real lists were read, and Debian was compared with a real machine. Ubuntu and Windows only in the tests
- Scans of images from Port: only from a fake. Port gives them since 2026.12.5
- What stops without a device: only in the tests, with made-up networks. Compare it with the real lab during the trial
- Shutting down through the agent, and whether a real device wakes up. The packet was only seen to arrive between two containers
- Backups of configurations: the file of pfSense only from its container, and that of Juniper only from the fake switch. Open: whether the permissions for Juniper are enough, and putting a copy back
- On a phone: measured and tried in Edge at the size of a phone, with a made-up fingerprint reader. Never on a real phone, and not in Safari
- OPNsense: the path for Kea leases, and whether its API can undo a change by itself

## Things that are easy to get wrong

- htmx leaves links inside an SVG alone. `map.js` presses a hidden link instead, or the page loads as a whole and the map forgets its zoom.
- What a floor map draws below the pins goes in the same `<svg>`, before them. An `<svg>` of its own would be covered by that of the pins, which catches every click.
- A part of a page that loads itself again: put `hx-get` on an element without links or forms in it, because those inherit `hx-target`, and give it `hx-sync="closest .shell:drop"`, so that it never cuts off what somebody just pressed. Don't use `hx-preserve`: with the focus inside, the page jumps.
- What follows something by itself has `data-live`. Only then a failed request is no reason to leave the page, which matters when an update restarts Nexus. For software it also listens to `moved`, which `live.js` passes on from `SoftwareHub`. Call `TellAsync` after the transaction, or pages load what was there before.
- `wwwroot/js/signalr.min.js` is the file of `@microsoft/signalr` 11.0.0, the same as in Port.
- `PasswordCheck.IsConfirmedAsync` has to come after the checks for role and two-factor, and before anything is changed. When it says no, return the page: the layout shows the dialog, which posts only the password to the same handler. A form with other fields would lose them.
- The worker of the agent runs from the installed program. On Windows that file can then be renamed, but not written to.
- Nexus gives an order to apply once. Anything that asks for work with the credential of an agent, such as a second worker, makes it look lost.
- `Device.Kind` decides what Nexus does with a device, `KindName` and `KindIcon` are what a person sees. Set it with `Device.Choose`, never through `Entered.Kind`, or a type of your own stays in front of it.
- `Device.Phases` is only what a person entered. Which phase something is on is `Cabling.PhasesOf`.
- A source of something that Nexus doesn't reach over the network itself, such as a meter behind a gateway, has to be left out in `TopologyReader.ProtectAsync`.
- `DeviceChanger.SwitchAsync` is the only way without a preview. Anything new that it should do needs a decision first.
- The buttons to switch belong to a form of their own, with `form="switch"`. Inside the form around a table, Enter would press the first one.
- A new `DeviceKind` goes at the end, needs an icon in `Labels.Icon`, and a place in `IsSmartHome` when it belongs there.
- A new `WorkAction` can't be read by an older worker, which then fails at every start. Have the worker say that it knows it, as with `WorkRequest.KnowsPower`, and check that before an order is made. `WorkRequest.KnowsCheck` is the second one.
- Whether an agent is silent is one question, and whether that means anything another. Ask `AgentPresence.At`, and not `Agent.IsSilent`.
- `SoftwareJob.Machine` is who does it. For waking, that is not the device it is about: use `Subject`.
- An agent watches its UPS between two reports, and only reports early when `UpsReader.Condition` changes. Never put the charge or the load in there: those change all the time.
- `SoftwareChanger.ByBatteryAsync` is the only place that shuts something down without a person at that moment. It listens to `BatteryRule.SourceId` only. Never let it use what another agent says about the same UPS.
- A UPS that `IsLost` arrives without anything else. `RecogniseUpsAsync` puts back what was known.
- `VulnerabilityLists` may only fetch whole lists. An address with a CVE or package in it would tell somebody what is here.
- A collector has to put everything it could not read in `Snapshot.Problems`. Otherwise the run counts as complete, and what was not read looks deleted.
- What an agent reports is input from a stranger. Clean it in `ReportFromAgent.Understand`, and keep it out of anything that decides about protected paths.
- The web page of a TP-Link answers 200 to everything, also when signed out. Whether a page is the right one only shows from the values in it.
- An optional secret of a source is dropped when all optional fields are left empty on editing, unless all of them are secret: then the stored one stays, and only a new source gets rid of it.
- `PinnedHttp` also reaches addresses without HTTPS. A collector that allows those has to check `IsEncrypted` before it sends a secret.
- `ThreadReader` keeps in memory which Matter devices use Thread, because finding out sends each a question over the radio. Never call `matter/node_diagnostics` for every collection.
- `MeshReader` keeps in memory that it is asking. After a restart of Nexus the page shows what was known before, and somebody can ask again.
- A `Link` of Redfish comes from the other side, and the password goes wherever it points. Always read it with `RedfishSession.Link` or `Path`.
- `ProtectedPaths.AnswerWhenOff` is only for turning off. The address and the port of such a device stay protected, so don't take it out of `Devices`.
- `DeviceFact.IsRunning` is for virtual machines, and the overview counts them by it. Whether a server is on is `HardwareFact.IsOn`.
- A Zigbee device is no `managed` device in `TopologyReader`: without that, each would be a gap in the protected paths and block changes.
- The text of a configuration may never get into a log, an exception or a page. Only `ConfigLine.Shown` may be shown, never `Raw`.
- `Features/Backups` and `ConfigBackup` are copies of configurations that Nexus keeps. `Features/MachineBackups` and `BackupServerFact` are about what Proxmox Backup Server and Veeam keep.
- A backup server is one record. A store in it that can't be read has to be `IsUnread`, or its backups look deleted. `BackupServerFact.KeepFrom` then keeps them.
- What an agent read from Veeam has a time of its own, `BackupServerFact.ReadAt`, which can be older than the report. Without one in the report, `KeepBackupsAsync` keeps what was known.
- `VeeamReader.Script` gets no input and only reads. Its account may change everything in Veeam, so keep it that way. `dev/FakeVeeamModule` has to have every cmdlet that it uses.
- `FakeGate` and `FakePort` have to follow `ListHostsForPrograms` in Gate and `InventoryApi` in Port. Nothing checks that by itself.
- `FakeHomeAssistant` follows the source of Home Assistant 2026.12. Its lists of entities and problems are not a documented API, so look there first when reading fails after an update.
- `DeviceFact.Key` has to mean the same device forever. Ids that are given out again, such as VM numbers, need something added.
- Code that uses `Reconciler` needs a transaction with `NexusLock.Inventory`, and saves by itself.
- A new page needs a line in `Roles_limit_pages_and_posts` and `Signed_out_visitors_are_sent_to_sign_in` in `AppTests`. An anonymous endpoint fails `Only_the_listed_endpoints_are_anonymous` until it is listed there on purpose.
- `ViewData["Section"]` has to match the name in `Current("...")` in `_Layout.cshtml`, or the menu doesn't mark the page.
- `Network.Prefix` can be null: a VLAN of which nobody knows the range. Use `Network.Contains`.
- An `IChanger` throws `ChangeRefusedException` only when nothing was changed for certain. Any other exception counts as "outcome unknown".
- Properties of JSON columns come back sorted differently from PostgreSQL. `NetworkJson.Options` allows for that in types with a `$type`.
- A release is made with Actions > Release > Run workflow, on `main`. When a registry refuses an image once, run the failed jobs again: nothing is public until all of them pass.
- GitHub drops the output of a job when it has a piece of a secret in it. The public key ends like the last line of the private one, so the release passes it on in pieces with dots.
- An update runs `install` of the new version, started by the old one. So `install` has to keep working without questions, and must not wait for its own updater.
- `.gitignore` leaves out every folder named `bin` or `obj`, and every folder whose name starts with `Backup` except `Features/Backups`. Something that a test needs must not be in one: it works on your machine and fails in CI.
- After a change that makes a source bring more than before, such as another network to scan, set `Source.SettledAt` to later. Otherwise everything it adds counts as a new device, and gives an alert.
- A `<form>` with its own `action` has no antiforgery token unless it says `asp-antiforgery="true"`. `SubmitAsync` in the tests checks for that.
- A form field named `item`, `length` or `submit` can't be reached through `form.elements` or the form in JavaScript: those are built-in names.
- `wwwroot/icons.svg` only has the icons in use. Copy a new one from Heroicons 2.2.0 outline. Only draw one when that set has nothing like it, as the guidelines say under Iconography.
