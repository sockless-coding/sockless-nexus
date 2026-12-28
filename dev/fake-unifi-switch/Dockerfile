# A made-up UniFi switch that answers over SNMPv3 with the encryption that UniFi uses. The server is net-snmp, so it shares no code with Nexus.
#   docker build -t fake-unifi-switch dev/fake-unifi-switch && docker run --rm -p 127.0.0.1:16100:161/udp fake-unifi-switch
FROM alpine:3
RUN apk add --no-cache net-snmp python3
COPY snmpd.conf /etc/snmp/snmpd.conf
COPY tables.py answers.txt /srv/
EXPOSE 161/udp
CMD ["snmpd", "-f", "-Lo", "-C", "-c", "/etc/snmp/snmpd.conf", "udp:161"]
