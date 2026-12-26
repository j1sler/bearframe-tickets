#!/bin/bash
# One CA that signs the domain controller, and a second one that has nothing to do with it.
set -e
cd /certificates
for ca in ca other; do
  openssl req -x509 -newkey rsa:2048 -nodes -days 7 -subj "/CN=Test CA $ca" -keyout $ca.key -out $ca.crt 2> /dev/null
done
openssl req -newkey rsa:2048 -nodes -subj "/CN=dc1.lab.example" -keyout dc.key -out dc.csr 2> /dev/null
openssl x509 -req -in dc.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 7 -extfile <(echo "subjectAltName=DNS:dc1.lab.example") -out dc.crt 2> /dev/null
