#!/bin/bash
# Works without special container rights: file permissions of Windows go into ordinary attributes instead of protected ones.
set -e
mkdir -p /tls && cp /certificates/dc.crt /certificates/dc.key /certificates/ca.crt /tls/ && chmod 600 /tls/dc.key
samba-tool domain provision --realm=LAB.EXAMPLE --domain=LAB --server-role=dc --dns-backend=NONE --host-name=dc1 --host-ip=127.0.0.1 \
  --adminpass="$(cat /run/secrets/directory-admin.pass)" \
  --option="acl_xattr:security_acl_name = user.NTACL" --option="dns update command = /bin/true" --option="spn update command = /bin/true" \
  --option="tls enabled = yes" --option="tls keyfile = /tls/dc.key" --option="tls certfile = /tls/dc.crt" --option="tls cafile = /tls/ca.crt" \
  > /tmp/provision.log 2>&1 || { tail -30 /tmp/provision.log; exit 1; }
exec samba --foreground --no-process-group --debug-stdout -d1
