# A throwaway Active Directory for tests, made from official Debian packages. Never use it for real people.
FROM debian:13-slim@sha256:faa19aad47c2bab02ff384beff2e98af8a452d6a089015a639b502e123d48979
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends samba-ad-dc samba-ad-provision samba ldb-tools openssl \
 && rm -rf /var/lib/apt/lists/* /etc/samba/smb.conf
COPY start.sh certificates.sh /
CMD ["bash", "/start.sh"]
