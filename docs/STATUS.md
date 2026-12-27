# Where the project stands

Last updated: 2026-12-27. Read this first when picking the work up again, and update it at the end of a session.

## Done

- The plan: [plan.md](plan.md). No code yet.

## Next

1. Phase 0, first checkbox: solution, build settings, database, tests. Nothing blocks it; PostgreSQL is assumed
2. Before Phase 3 and 4: the open questions at the end of the plan about `sudo` on pfSense and UniFi switches

## Not proven yet

- Nothing was tried against a real device. "What each source gives" in the plan comes from documentation, and for UniFi from the published schema for Network 10.1.68
- pfSense: running scripts over SSH without installing anything, what the `nexus` user can read without `sudo`, and the undo timer
- Juniper: that older EX switches announce confirmed commits over NETCONF, their VLAN syntax, and whether SSH.NET can connect to them
- TP-Link Easy Smart: that they really have no SNMP or LLDP. No source says either way
- OPNsense: the path for Kea leases, and whether its API can undo a change by itself

## Things that are easy to get wrong

Add traps here as they are found.
