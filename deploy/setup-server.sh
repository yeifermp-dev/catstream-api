#!/usr/bin/env bash
# One-time host setup for the CatStream API deploy job.
# Run from a checkout of this repo, as the runner user:
#   sudo bash deploy/setup-server.sh "$USER"
set -euo pipefail

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
  echo "usage: sudo bash deploy/setup-server.sh \"\$USER\""
  exit 0
fi

if [[ "${EUID}" -ne 0 ]]; then
  echo 'run this script with sudo, from the runner account' >&2
  echo "usage: sudo bash deploy/setup-server.sh \"\$USER\"" >&2
  exit 1
fi

runner="${1:-${SUDO_USER:-}}"
if [[ -z "${runner}" || "${runner}" == "root" ]]; then
  echo "pass the runner account: sudo bash deploy/setup-server.sh \"\$USER\"" >&2
  exit 1
fi

if [[ ! "${runner}" =~ ^[A-Za-z_][A-Za-z0-9_-]*$ ]]; then
  echo 'runner user must be a simple account name' >&2
  exit 1
fi

if ! id "${runner}" >/dev/null 2>&1; then
  echo "account does not exist: ${runner}" >&2
  exit 1
fi

runner_group="$(id -gn "${runner}")"
if [[ ! "${runner_group}" =~ ^[A-Za-z_][A-Za-z0-9_-]*$ ]]; then
  echo 'runner primary group must be a simple name' >&2
  exit 1
fi

for cmd in /usr/bin/systemctl /usr/bin/journalctl /usr/bin/install /usr/sbin/visudo; do
  if [[ ! -x "${cmd}" ]]; then
    echo "required command is missing: ${cmd}" >&2
    exit 1
  fi
done

missing=()
command -v rsync >/dev/null 2>&1 || missing+=(rsync)
command -v curl >/dev/null 2>&1 || missing+=(curl)
if ((${#missing[@]} > 0)); then
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -y
  apt-get install -y "${missing[@]}"
fi

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
unit_src="${script_dir}/catstream-api.service"
sudoers_src="${script_dir}/catstream-api.sudoers"
if [[ ! -f "${unit_src}" || ! -f "${sudoers_src}" ]]; then
  echo 'run this script from a checkout that contains deploy/catstream-api.service and deploy/catstream-api.sudoers' >&2
  exit 1
fi

render() {
  local src=$1 dest=$2
  sed \
    -e "s|__RUNNER_USER__|${runner}|g" \
    -e "s|__RUNNER_GROUP__|${runner_group}|g" \
    "${src}" > "${dest}"
  if grep -Eq '__RUNNER_USER__|__RUNNER_GROUP__' "${dest}"; then
    echo "template still contains placeholders: ${src}" >&2
    exit 1
  fi
}

install -d -o "${runner}" -g "${runner_group}" -m 755 /opt/catstream-api
install -d -o root -g root -m 755 /etc/catstream-api

tmp_unit="$(mktemp)"
tmp_sudoers="$(mktemp)"
sudoers_backup=""
cleanup() {
  rm -f "${tmp_unit}" "${tmp_sudoers}"
  if [[ -n "${sudoers_backup}" ]]; then
    rm -f "${sudoers_backup}"
  fi
}
trap cleanup EXIT

render "${unit_src}" "${tmp_unit}"
render "${sudoers_src}" "${tmp_sudoers}"
chown root:root "${tmp_sudoers}"
chmod 440 "${tmp_sudoers}"
visudo -cf "${tmp_sudoers}"

install -m 644 -o root -g root "${tmp_unit}" /etc/systemd/system/catstream-api.service
if [[ -f /etc/sudoers.d/catstream-api ]]; then
  sudoers_backup="$(mktemp)"
  cp -a /etc/sudoers.d/catstream-api "${sudoers_backup}"
fi
install -m 440 -o root -g root "${tmp_sudoers}" /etc/sudoers.d/catstream-api
if ! visudo -c; then
  if [[ -n "${sudoers_backup}" ]]; then
    install -m 440 -o root -g root "${sudoers_backup}" /etc/sudoers.d/catstream-api
    echo 'sudoers validation failed; restored the previous file' >&2
  else
    rm -f /etc/sudoers.d/catstream-api
    echo 'sudoers validation failed; removed /etc/sudoers.d/catstream-api' >&2
  fi
  exit 1
fi

systemctl daemon-reload
systemctl enable catstream-api
if systemctl is-active --quiet catstream-api; then
  systemctl restart catstream-api
fi

echo "Enabled catstream-api for ${runner}."
echo 'The service is not started until the first deploy writes /etc/catstream-api/env.'
echo 'Set the database secret with an interactive prompt, not on the command line:'
echo '  gh secret set DATABASE_URL -R yeifermp-dev/catstream-api'
