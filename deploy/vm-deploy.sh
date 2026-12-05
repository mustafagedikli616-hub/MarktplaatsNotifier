#!/usr/bin/env bash
# Runs on the VM as user marktplaats-bot. It is the ONLY thing the GitHub deploy key may run
# (forced command in ~/.ssh/authorized_keys), so a leaked key can't open a shell.
#
#   deploy <commit>   read a .tgz build from stdin, install it, switch to it, restart, verify
#   rollback          switch back to the previous build and restart
#   status            show which build is live
set -euo pipefail

BASE=/home/marktplaats-bot
RELEASES="$BASE/releases"
CURRENT="$BASE/current"
SERVICE=marktplaats-bot
KEEP=3

# With a forced command, the requested command arrives in SSH_ORIGINAL_COMMAND.
read -r ACTION ARG _ <<< "${SSH_ORIGINAL_COMMAND:-${*:-}}" || true

restart_and_check() {
  sudo /usr/bin/systemctl restart "$SERVICE"
  sleep 20
  systemctl is-active --quiet "$SERVICE"
}

case "${ACTION:-}" in
  deploy)
    [[ "${ARG:-}" =~ ^[0-9a-f]{7,40}$ ]] || { echo "bad commit id"; exit 2; }
    mkdir -p "$RELEASES"
    TARGET="$RELEASES/$ARG"
    TMP="$TARGET.tmp.$$"
    rm -rf "$TMP"; mkdir -p "$TMP"
    head -c 300000000 | tar -xzf - -C "$TMP"
    [ -f "$TMP/MarktplaatsNotifier.dll" ] || { rm -rf "$TMP"; echo "build is missing MarktplaatsNotifier.dll"; exit 3; }
    rm -rf "$TARGET"; mv "$TMP" "$TARGET"

    PREVIOUS="$(readlink -f "$CURRENT" 2>/dev/null || true)"
    ln -sfn "$TARGET" "$CURRENT"
    if restart_and_check; then
      echo "deployed $ARG"
    else
      echo "new build did not stay up, rolling back"
      if [ -n "$PREVIOUS" ] && [ -d "$PREVIOUS" ]; then
        ln -sfn "$PREVIOUS" "$CURRENT"
        restart_and_check || true
      fi
      exit 4
    fi

    # Keep only the newest $KEEP builds (never the live one).
    LIVE="$(readlink -f "$CURRENT")"
    ls -1dt "$RELEASES"/*/ 2>/dev/null | sed 's:/$::' | tail -n +$((KEEP + 1)) | while read -r old; do
      [ "$old" = "$LIVE" ] || rm -rf "$old"
    done
    ;;
  rollback)
    LIVE="$(readlink -f "$CURRENT")"
    PREV="$(ls -1dt "$RELEASES"/*/ | sed 's:/$::' | grep -vx "$LIVE" | head -n 1)"
    [ -n "$PREV" ] || { echo "no previous build"; exit 5; }
    ln -sfn "$PREV" "$CURRENT"
    restart_and_check && echo "rolled back to $(basename "$PREV")"
    ;;
  status)
    echo "live: $(basename "$(readlink -f "$CURRENT" 2>/dev/null || echo none)")"
    systemctl is-active "$SERVICE" || true
    ;;
  *)
    echo "usage: deploy <commit> | rollback | status"; exit 1
    ;;
esac
