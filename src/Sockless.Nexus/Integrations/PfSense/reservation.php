/* One DHCP reservation: reads it, and changes it when asked to, the way pfSense's own page does. Everything that is checked here
 * is also checked by services_dhcp_edit.php and services_dhcp.php of pfSense. */
require_once('config.inc');
require_once('util.inc');
require_once('pfsense-utils.inc');
require_once('interfaces.inc');
require_once('system.inc');
require_once('services.inc');
require_once('filter.inc');

/* Nothing was changed. */
function nexus_refuse($why) {
	nexus_answer(['refused' => $why]);
}

$product = g_get('product_label') ?: 'pfSense';
$version = trim((string)@file_get_contents('/etc/version'));
if ($product !== 'pfSense' || !in_array($version, $input['versions'], true)) {
	nexus_refuse("Changes were never tested on {$product} {$version}, so Nexus doesn't make any there. Reading still works.");
}
if (!$input['undo'] && (is_subsystem_dirty('dhcpd') || is_subsystem_dirty('hosts') || is_subsystem_dirty('unbound'))) {
	nexus_refuse('Someone saved changes to DHCP or DNS there that are not applied yet. Apply them on the firewall first.');
}

/* The network that the address is in. */
$if = null;
foreach (get_configured_interface_list() as $id) {
	$own = get_interface_ip($id);
	$bits = get_interface_subnet($id);
	if (is_ipaddrv4($own) && $bits && is_ipaddrv4($input['near']) && ip_in_subnet($input['near'], gen_subnet($own, $bits) . "/{$bits}")) {
		$if = $id;
		break;
	}
}
if ($if === null) {
	nexus_refuse('The address is in none of the networks of the firewall.');
}
$name = convert_friendly_interface_to_friendly_descr($if);
if (!config_path_enabled("dhcpd/{$if}")) {
	nexus_refuse("The DHCP server is turned off for {$name}.");
}

$maps = array_values(array_filter((array)config_get_path("dhcpd/{$if}/staticmap", []), 'is_array'));
$at = null;
foreach ($maps as $index => $map) {
	if (strtolower($map['mac'] ?? '') === $input['mac']) {
		if ($at !== null) {
			nexus_refuse("There are several reservations for this MAC address in {$name}.");
		}
		$at = $index;
	}
}
$describe = fn($map) => $map === null ? null : ['ip' => $map['ipaddr'] ?? '', 'hostname' => $map['hostname'] ?? '', 'description' => $map['descr'] ?? ''];
$now = $describe($at === null ? null : $maps[$at]);
$after = $input['after'];

if ($after === null) {
	/* What Nexus doesn't know, it could not put back. */
	$known = ['mac', 'ipaddr', 'hostname', 'descr', 'cid', 'arp_table_static_entry'];
	foreach ($at === null ? [] : $maps[$at] as $key => $value) {
		if (!in_array($key, $known, true) && !empty($value) && $value !== 'e30=') {
			nexus_refuse("This reservation has more settings ({$key}). Remove it on the firewall itself.");
		}
	}
	if ($at !== null && (!empty($maps[$at]['cid']) || !empty($maps[$at]['arp_table_static_entry']))) {
		nexus_refuse('This reservation has a client identifier or a fixed ARP entry. Remove it on the firewall itself.');
	}
} else {
	$ip = $after['ip'];
	$own = get_interface_ip($if);
	$bits = get_interface_subnet($if);
	if ($after['hostname'] !== '' && (!is_hostname($after['hostname']) || !is_unqualified_hostname($after['hostname']) || str_ends_with($after['hostname'], '-'))) {
		nexus_refuse('The name may only have letters, digits and hyphens, without a domain.');
	}
	$ranges = [config_get_path("dhcpd/{$if}/range", [])];
	foreach ((array)config_get_path("dhcpd/{$if}/pool", []) as $pool) {
		$ranges[] = $pool['range'] ?? [];
	}
	foreach ($ranges as $range) {
		if (!empty($range['from']) && !empty($range['to']) && is_inrange_v4($ip, $range['from'], $range['to'])) {
			nexus_refuse("{$ip} is among the addresses that {$name} gives out by itself ({$range['from']} to {$range['to']}). Choose one outside of them.");
		}
	}
	if (!is_ipaddrv4($ip) || !ip_in_subnet($ip, gen_subnet($own, $bits) . "/{$bits}") || in_array($ip, [gen_subnetv4($own, $bits), gen_subnetv4_max($own, $bits), $own], true)) {
		nexus_refuse("{$ip} can't be used in {$name}.");
	}
	foreach ($maps as $index => $map) {
		if ($index !== $at && ($map['ipaddr'] ?? '') === $ip) {
			nexus_refuse("{$ip} is reserved for " . (($map['hostname'] ?? '') ?: ($map['mac'] ?? 'something else')) . ' already.');
		}
	}
}

$notes = [];
$dns = config_path_enabled('unbound') ? 'unbound' : (config_path_enabled('dnsmasq') ? 'dnsmasq' : null);
if ($after !== null && $after['hostname'] !== '' && !dhcp_is_backend('kea') && $dns && !config_path_enabled($dns, 'regdhcpstatic')) {
	$notes[] = 'The firewall does not put the names of reservations into its DNS. That is a setting of its DNS server: Static DHCP.';
}
if (!$input['apply']) {
	nexus_answer(['interface' => $name, 'now' => $now, 'notes' => $notes]);
}

if ($now !== $input['expected']) {
	nexus_refuse('The reservation is no longer what the preview showed.');
}

if ($after === null) {
	array_splice($maps, $at, 1);
} else {
	$map = array_merge($at === null ? ['mac' => $input['mac']] : $maps[$at], ['ipaddr' => $after['ip'], 'hostname' => $after['hostname'], 'descr' => $after['description']]);
	if ($at === null) {
		$maps[] = $map;
	} else {
		$maps[$at] = $map;
	}
	usort($maps, fn($a, $b) => ipcmp($a['ipaddr'] ?? '', $b['ipaddr'] ?? ''));
}
config_set_path("dhcpd/{$if}/staticmap", $maps);
if (!is_array(write_config('Sockless Nexus: DHCP reservation of ' . $input['mac'] . ' changed'))) {
	nexus_answer(['problem' => 'The firewall could not save its configuration.']);
}
mark_subsystem_dirty('dhcpd');

/* The same as the button "Apply Changes". Newer versions have a function for it. */
@include_once('www/services_dhcp.inc');
if (function_exists('dhcp_apply_changes')) {
	$failed = dhcp_apply_changes();
} else {
	if (config_path_enabled('dnsmasq') && config_path_enabled('dnsmasq', 'regdhcpstatic') && dhcp_is_backend('isc')) {
		$failed = services_dnsmasq_configure();
	} elseif (config_path_enabled('unbound') && config_path_enabled('unbound', 'regdhcpstatic') && dhcp_is_backend('isc')) {
		$failed = services_unbound_configure();
	} else {
		$failed = services_dhcpd_configure();
	}
	if (!$failed) {
		clear_subsystem_dirty('hosts');
		clear_subsystem_dirty('dhcpd');
	}
	$failed = filter_configure() || $failed;
}
nexus_answer(['problem' => $failed ? 'The setting is stored, but the DHCP or DNS server of the firewall did not take it.' : null]);
