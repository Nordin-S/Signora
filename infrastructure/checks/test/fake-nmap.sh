#!/usr/bin/env bash
# A stand-in for nmap on the PATH of run-local.sh. FAKE_NMAP_TLS (ok|old|none) answers the
# ssl-enum-ciphers scan, FAKE_NMAP_SCAN (clean|open|timeout) the origin scan. Arguments are appended
# to FAKE_NMAP_LOG so the test can check the scan settings.
echo "nmap $*" >>"${FAKE_NMAP_LOG:?}"
if [[ " $* " == *" --script "* ]]; then
  case "${FAKE_NMAP_TLS:?}" in
    ok) printf '443/tcp open https\n| ssl-enum-ciphers:\n|   TLSv1.2:\n|     ciphers:\n|   TLSv1.3:\n|     ciphers:\n' ;;
    old) printf '443/tcp open https\n| ssl-enum-ciphers:\n|   TLSv1.0:\n|     ciphers:\n|   TLSv1.2:\n|     ciphers:\n' ;;
    none) printf 'Note: Host seems down.\n' ;;
  esac
else
  case "${FAKE_NMAP_SCAN:?}" in
    clean) printf 'Host: 192.0.2.1 ()\tStatus: Up\n' ;;
    open) printf 'Host: 192.0.2.1 ()\tPorts: 5432/open/tcp//postgresql///\n' ;;
    timeout) ;;
  esac
fi
