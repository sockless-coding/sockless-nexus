# Answers NETCONF like an older Juniper EX switch, with nothing but old encryption. It is not a switch: the replies in replies/
# were written from the element names in Juniper's own tools, not recorded from a device. For tests only.
FROM alpine:3.23
RUN apk add --no-cache openssh-server python3 && ssh-keygen -q -t rsa -b 2048 -N '' -f /etc/ssh/ssh_host_rsa_key \
 && adduser -D -s /bin/sh nexus && sed -i 's/^nexus:!/nexus:*/' /etc/shadow && mkdir -m 700 /home/nexus/.ssh && mkdir /state && chown nexus /state
COPY sshd_config /etc/ssh/sshd_config
COPY netconf.py config.py running.xml committed.txt /fake/
COPY replies/ /fake/replies/
EXPOSE 830
CMD ["/usr/sbin/sshd", "-D", "-e"]
