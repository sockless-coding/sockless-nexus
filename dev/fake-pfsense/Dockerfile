# pfSense's own PHP code on Linux, behind SSH, so that the scripts of Nexus run against the real functions. What only exists
# on FreeBSD is replaced: the PHP module (stubs.php) and the programs in commands/. It looks up no names: pfSense makes itself
# the DNS server, which does not run here, and every sign-in would wait for it. It is not a firewall. For tests only.
FROM php:8.3-cli-bookworm
# Commits of github.com/pfsense/pfsense: RELENG_2_7_2, and master from December 2026.
ARG COMMIT=ec956d343e6cd2db69caa23ba647a19d18fdbc3a
RUN apt-get update && apt-get install -y --no-install-recommends openssh-server sudo libxml2-dev \
 && docker-php-ext-install -j"$(nproc)" sockets gettext shmop pcntl sysvsem >/dev/null \
 && pear install Net_IPv6-1.3.0b4 >/dev/null && sed -i -E 's/(\$[a-zA-Z_]+)\{([^}]+)\}/\1[\2]/g' /usr/local/lib/php/Net/IPv6.php && rm -rf /var/lib/apt/lists/*
RUN curl -sSfL "https://codeload.github.com/pfsense/pfsense/tar.gz/$COMMIT" -o /tmp/pfsense.tgz \
 && mkdir /tmp/pfsense && tar -xzf /tmp/pfsense.tgz -C /tmp/pfsense --strip-components=1 --wildcards '*/src/etc/*' '*/src/usr/local/pfSense/include/*' \
 && mkdir -p /cf/conf/backup /var/db /var/run/kea /var/etc /var/dhcpd/etc /var/dhcpd/var/db /var/unbound /usr/local/pkg /fake /run/sshd \
 && cp -r /tmp/pfsense/src/etc/inc /etc/inc && cp -r /tmp/pfsense/src/usr/local/pfSense /usr/local/ && sed -i '0,/<?php/s//<?php require_once("\/fake\/stubs.php");/' /etc/inc/globals.inc && cp /tmp/pfsense/src/etc/version /etc/version && ln -s /cf/conf /conf && ln -s /usr/bin/sudo /usr/local/bin/sudo && rm -rf /tmp/pfsense*
RUN mkdir -p /usr/local/lib/php/Auth /usr/local/lib/php/XML/RPC2 /usr/local/lib/php/Crypt && for f in Auth/RADIUS XML/RPC2/Client XML/RPC2/Server Crypt/CHAP Mail; do echo "<?php" > /usr/local/lib/php/$f.php; done && mkdir -p /usr/local/www/includes && echo "<?php" > /usr/local/www/includes/functions.inc.php
COPY stubs.php /fake/stubs.php
COPY commands/ /fake/bin/
COPY config.xml /cf/conf/config.xml
RUN chmod +x /fake/bin/* && ln -sf /fake/bin/arp /usr/sbin/arp && chmod 600 /cf/conf/config.xml \
 && printf 'include_path=".:/etc/inc:/usr/local/pfSense/include:/usr/local/pfSense/include/www:/usr/local/lib/php"\nerror_reporting=22519\ndisplay_errors=0\n' > /usr/local/etc/php/conf.d/fake.ini \
 && useradd -m -s /bin/sh nexus && useradd -m -s /bin/sh nosudo && usermod -p '*' nexus && usermod -p '*' nosudo && mkdir -m 700 /home/nexus/.ssh /home/nosudo/.ssh \
 && printf 'nexus ALL=(root) NOPASSWD: /usr/local/bin/php\n' > /etc/sudoers.d/nexus \
 && sed -i "s/^hosts:.*/hosts: files/" /etc/nsswitch.conf && ssh-keygen -A && printf 'PasswordAuthentication no\nUsePAM no\n' > /etc/ssh/sshd_config.d/fake.conf
EXPOSE 22
CMD ["/usr/sbin/sshd", "-D", "-e"]
