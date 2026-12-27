<?php
/* What pfSense's own PHP module offers on FreeBSD, as far as the scripts of Nexus reach it. Answers come from /fake. */
function pfSense_get_ifaddrs($interface) {
	$all = json_decode(file_get_contents('/fake/interfaces.json'), true);
	return $all[$interface] ?? null;
}
function pfSense_get_interface_addresses($interface) {
	return pfSense_get_ifaddrs($interface);
}
function pfSense_interface_listget() {
	return array_keys(json_decode(file_get_contents('/fake/interfaces.json'), true));
}
function pfSense_interface_getmtu($interface) {
	return 1500;
}
function pfSense_fsync($path) {
	return true;
}
