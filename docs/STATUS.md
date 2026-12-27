# Where the project stands

Last updated: 2026-12-27. Read this first when picking the work up again, and update it at the end of a session.

## Done

- The plan: [plan.md](plan.md)
- Phase 0, on the branch `feature/phase-0`: first setup, sign-in with optional two-factor, three roles, users, audit log, the shell from the guideline, the container with Compose, and CI

## Next

1. Phase 1: devices by hand. Start with the entities in "Data model" in the plan, then the list, create and edit pages
2. Before Phase 3 and 4: the open questions at the end of the plan about `sudo` on pfSense and UniFi switches

## Not proven yet

- The CI workflow has not run on GitHub. Its steps were run by hand on Windows with Docker Desktop
- Nexus behind Sockless Gate, with TLS and a hostname of its own
- Nothing was tried against a real device. "What each source gives" in the plan comes from documentation, and for UniFi from the published schema for Network 10.1.68
- pfSense: running scripts over SSH without installing anything, what the `nexus` user can read without `sudo`, and the undo timer
- Juniper: that older EX switches announce confirmed commits over NETCONF, their VLAN syntax, and whether SSH.NET can connect to them
- TP-Link Easy Smart: that they really have no SNMP or LLDP. No source says either way
- OPNsense: the path for Kea leases, and whether its API can undo a change by itself

## Things that are easy to get wrong

- A new page needs a line in `Roles_limit_pages_and_posts` and `Signed_out_visitors_are_sent_to_sign_in` in `AppTests`. An anonymous endpoint fails `Only_the_listed_endpoints_are_anonymous` until it is listed there on purpose.
- `ViewData["Section"]` has to match the name in `Current("...")` in `_Layout.cshtml`, or the menu doesn't mark the page.
- `wwwroot/icons.svg` only has the icons in use. Copy a new one from Heroicons 2.2.0 outline.
