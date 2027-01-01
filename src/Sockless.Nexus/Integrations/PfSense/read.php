/* Reads what Nexus needs, through the functions of pfSense itself. It changes nothing. Only what is named here leaves the
 * firewall: the configuration also holds passwords and VPN keys. */
require_once('config.inc');
require_once('util.inc');
require_once('pfsense-utils.inc');
require_once('interfaces.inc');
require_once('system.inc');

$missing = array_values(array_filter(['config_get_path', 'get_configured_interface_list', 'get_real_interface', 'get_interface_addresses',
	'system_get_dhcpleases', 'system_get_arp_table', 'dhcp_is_backend'], fn($name) => !function_exists($name)));
if ($missing) {
	nexus_answer(['error' => 'This version of pfSense lacks ' . implode(', ', $missing) . '.']);
}

$problems = [];
$vlans = [];
foreach ((array)config_get_path('vlans/vlan', []) as $vlan) {
	if (!empty($vlan['vlanif'])) {
		$vlans[$vlan['vlanif']] = (int)$vlan['tag'];
	}
}

$interfaces = [];
$static = [];
foreach (get_configured_interface_list() as $id) {
	$settings = config_get_path("interfaces/{$id}", []);
	$real = get_real_interface($id);
	$now = $real ? (get_interface_addresses($real) ?: []) : [];
	$pools = [];
	if (config_path_enabled("dhcpd/{$id}")) {
		foreach (array_merge([config_get_path("dhcpd/{$id}", [])], (array)config_get_path("dhcpd/{$id}/pool", [])) as $pool) {
			if (is_array($pool) && !empty($pool['range']['from']) && !empty($pool['range']['to'])) {
				$pools[] = ['from' => $pool['range']['from'], 'to' => $pool['range']['to']];
			}
		}
	}
	$interfaces[] = [
		'id' => $id, 'name' => ($settings['descr'] ?? '') ?: strtoupper($id), 'device' => $real, 'vlan' => $vlans[$real] ?? null,
		'mac' => $now['macaddr'] ?? null, 'ip' => $now['ipaddr'] ?? null, 'bits' => $now['subnetbits'] ?? null,
		'ip6' => $now['ipaddr6'] ?? null, 'bits6' => $now['subnetbits6'] ?? null,
		'upstream' => !empty($settings['gateway']) || !is_ipaddrv4($settings['ipaddr'] ?? ''), 'pools' => $pools,
	];
	foreach ((array)config_get_path("dhcpd/{$id}/staticmap", []) as $map) {
		if (!empty($map['mac'])) {
			$static[] = ['interface' => $id, 'mac' => $map['mac'], 'ip' => $map['ipaddr'] ?? '', 'hostname' => $map['hostname'] ?? '', 'description' => $map['descr'] ?? ''];
		}
	}
}

$serving = array_filter(get_configured_interface_list(), fn($id) => config_path_enabled("dhcpd/{$id}"));
$kea = dhcp_is_backend('kea');
if ($serving) {
	$files = $kea ? ['/tmp/kea4-ctrl-socket', g_get('varrun_path') . '/kea/kea4-ctrl-socket'] : [g_get('dhcpd_chroot_path') . '/var/db/dhcpd.leases'];
	if (!array_filter($files, 'file_exists')) {
		$problems[] = 'The DHCP server is turned on, but its leases can not be read. Is it running?';
	}
}
$leases = [];
foreach (system_get_dhcpleases(false)['lease'] ?? [] as $lease) {
	if (($lease['act'] ?? '') === gettext('active') && !empty($lease['mac'])) {
		$leases[] = ['ip' => $lease['ip'], 'mac' => $lease['mac'], 'hostname' => $lease['hostname'] ?? '', 'since' => strtotime($lease['starts'] ?? '') ?: null];
	}
}

$arp = [];
$table = system_get_arp_table();
if (!is_array($table)) {
	$problems[] = 'The ARP table can not be read.';
	$table = [];
}
foreach ($table as $entry) {
	if (!empty($entry['mac-address']) && empty($entry['permanent']) && empty($entry['incomplete'])) {
		$arp[] = ['ip' => $entry['ip-address'], 'mac' => $entry['mac-address'], 'device' => $entry['interface'] ?? ''];
	}
}

/* What pfSense itself found when it last looked for a new version, such as for its dashboard. Only these two files are read:
 * its functions for this, and pfSense-upgrade, would look again when the result is old. That can replace the package manager. */
$updates = null;
$found = g_get('version_cache_file');
if ($found && is_file("{$found}.rc")) {
	$updates = [
		'result' => trim((string)@file_get_contents("{$found}.rc")), 'version' => explode(' ', trim((string)@file_get_contents($found)))[0],
		'at' => @filemtime("{$found}.rc") ?: null,
	];
}

nexus_answer([
	'updates' => $updates,
	'product' => g_get('product_label') ?: 'pfSense', 'version' => trim((string)@file_get_contents('/etc/version')), 'hostname' => config_get_path('system/hostname', ''),
	'dhcp' => $kea ? 'kea' : 'isc', 'interfaces' => $interfaces, 'static' => $static, 'leases' => $leases, 'arp' => $arp, 'problems' => $problems,
]);
