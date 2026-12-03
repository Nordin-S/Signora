#!/bin/bash -e
# player-spec.md §2.1 and §2.5, security.md PHYS-3.
if [ "${SIGNORA_IMAGE_FLAVOR}" = production ]; then
	# No console login anywhere and no remote login.
	systemctl mask getty@.service serial-getty@.service autovt@.service
	systemctl mask sshswitch.service 2>/dev/null || true
	DEBIAN_FRONTEND=noninteractive apt-get purge -y --auto-remove openssh-server
	userdel --remove "${FIRST_USER_NAME}"
	rm -f /etc/sudoers.d/010_pi-nopasswd
	# Every account locked (root already is).
	for user in $(cut -d: -f1 /etc/passwd); do
		usermod --lock "$user"
	done
	# Every shadow entry is now locked ("!") or has no password ("*").
	if awk -F: '$2 !~ /^[!*]/' /etc/shadow | grep -q .; then
		echo "accounts with a usable password: $(awk -F: '$2 !~ /^[!*]/ {print $1}' /etc/shadow)" >&2
		exit 1
	fi
else
	# The development user logs in only with the SSH key from the build; it has no password
	# ('*' is not a lock for sshd, so key logins keep working) and passwordless sudo.
	usermod --password '*' "${FIRST_USER_NAME}"
	sed -i -E 's/^#?[[:blank:]]*PasswordAuthentication.*/PasswordAuthentication no/' /etc/ssh/sshd_config
fi
