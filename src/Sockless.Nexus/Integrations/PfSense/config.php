/* Gives the whole configuration, for a backup. It changes nothing. Unlike read.php, this holds passwords and VPN keys, so it is only
 * used when an Admin turned backups on. */
$text = @file_get_contents('/cf/conf/config.xml');
if ($text === false || !str_contains($text, '</pfsense>')) {
	nexus_answer(['error' => 'Its configuration file could not be read completely.']);
}
nexus_answer(['config' => base64_encode($text)]);
