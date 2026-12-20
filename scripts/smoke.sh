#!/usr/bin/env bash
# End-to-end smoke test of the host and CLI with audio off, in a throwaway profile.
# Usage: scripts/smoke.sh [path-to-bspeak]   (defaults to the Debug build)
set -u
B="${1:-$(dirname "$0")/../src/BSpeak.Cli/bin/Debug/net10.0/bspeak.exe}"
export BSPEAK_HOME="${TMPDIR:-${TEMP:-/tmp}}/bspeak-smoke-$$"
mkdir -p "$BSPEAK_HOME"
# Start with audio disabled; the first command would otherwise auto-start a host with audio on.
cat > "$BSPEAK_HOME/config.json" <<'EOF'
{ "audio": { "enabled": false }, "room": { "userGapMs": 300, "shutdownWhenEmptySeconds": 2 } }
EOF
fail=0
check() { local want="$1" got="$2" what="$3"; if [ "$want" = "$got" ]; then echo "ok   $what"; else echo "FAIL $what (exit $got, wanted $want)"; fail=1; fi; }
# Waits up to 20 s for a line in a host log: a single grep can run before the host has written it. Fails if it never appears.
log_has() { local log="$1" text="$2"; for _ in $(seq 1 100); do grep -q "$text" "$log" 2>/dev/null && return 0; sleep 0.2; done; return 1; }

hostpid() { grep -o '"pid": [0-9]*' "$BSPEAK_HOME/host.json" 2>/dev/null | grep -o '[0-9]*$'; }

# An unknown command is refused before anything runs: a typo, or a command from a newer release, never starts a host.
"$B" host frob > /dev/null 2>&1; check 2 $? "an unknown verb is a usage error"
"$B" frob > /dev/null 2>&1; check 2 $? "an unknown command is a usage error"
"$B" romm tui 2>&1 >/dev/null | grep -q "Did you mean 'bspeak room tui'"; check 0 $? "a mistyped command suggests the one it is close to"
# So is a value the command cannot use: it is checked before anything can start the host.
"$B" volume put 200 > /dev/null 2>&1; check 2 $? "a volume out of range is a usage error"
"$B" turns put sideways > /dev/null 2>&1; check 2 $? "an unknown turn mode is a usage error"
"$B" listening patch --mode sometimes > /dev/null 2>&1; check 2 $? "an unknown listening mode is a usage error"
[ ! -f "$BSPEAK_HOME/host.json" ] && [ ! -f "$BSPEAK_HOME/host.log" ]; check 0 $? "an unknown command or an invalid value starts no host"
# Choosing models works with plain arguments, never prompts when piped, and starts no host.
"$B" model patch < /dev/null > /dev/null 2>&1; check 2 $? "model patch with nothing to change is a usage error when piped, not a prompt"
"$B" model patch --stt huge > /dev/null 2>&1; check 2 $? "an unknown speech to text model is refused"
"$B" model patch --backend cpu | grep -q '"setting": "stt.backend"'; check 0 $? "model patch changes the backend"
"$B" model get | grep -q '"why": "chosen"'; check 0 $? "model get says the CPU was chosen"
grep -q '"userGapMs": 300' "$BSPEAK_HOME/config.json"; check 0 $? "model patch leaves the other settings alone"
"$B" model patch --backend auto > /dev/null; check 0 $? "and changes it back"
[ ! -f "$BSPEAK_HOME/host.json" ]; check 0 $? "choosing models starts no host"
"$B" participant post --name Atlas > /dev/null; check 0 $? "join Atlas (auto-starts the host)"
# host post on a running host reports it and starts nothing.
posted=$(hostpid)
"$B" host post > "$BSPEAK_HOME/post.json"; check 0 $? "host post on a running host is exit 0"
[ -n "$posted" ] && [ "$(hostpid)" = "$posted" ] && grep -q "\"pid\": $posted" "$BSPEAK_HOME/post.json"; check 0 $? "host post on a running host starts nothing and prints its status"
"$B" host post --port 1 > /dev/null; check 1 $? "host post with a port the running host cannot honor is refused"
"$B" participant post > "$BSPEAK_HOME/nova.json"; check 0 $? "join with a pooled name"
grep -q '"Nova"' "$BSPEAK_HOME/nova.json"; check 0 $? "pooled name is Nova"
"$B" participant post --name Nora > /dev/null; check 1 $? "a name that sounds like Nova is refused"

"$B" utterance list --as Atlas --after 0 --wait --timeout 20 > "$BSPEAK_HOME/wait.json" & waiter=$!
sleep 1
"$B" utterance post "Atlas, run the tests please." > /dev/null
wait $waiter; check 0 $? "a waiting agent wakes when you speak"
grep -q '"forYou": true' "$BSPEAK_HOME/wait.json"; check 0 $? "the utterance is for Atlas"

"$B" speech post "Tests finished. Two failures in the parser." --as Atlas --reply-to 1 --wait > "$BSPEAK_HOME/speech.json"; check 0 $? "speech post --wait returns after playback"
grep -q '"state": "finished"' "$BSPEAK_HOME/speech.json"; check 0 $? "the speech finished"

"$B" speech post $'Changes:\n- parser' --as Atlas > /dev/null; check 1 $? "markdown is refused"
"$B" speech post "Hello." --as Bob > /dev/null; check 1 $? "unknown participant is refused"
"$B" utterance post "Atlas, which parser?" > /dev/null
"$B" speech post "Old answer." --as Atlas --reply-to 1 > /dev/null; check 1 $? "a stale reply is refused (conversation-moved-on)"

"$B" utterance post "Stop listening." > /dev/null
"$B" listening get | grep -q '"listening": false'; check 0 $? "saying stop listening pauses"
"$B" utterance post "Atlas, are you there?" | grep -q '"delivered": false'; check 0 $? "paused speech is not delivered"
"$B" utterance post "Start listening." > /dev/null
"$B" listening get | grep -q '"listening": true'; check 0 $? "saying start listening resumes"

"$B" utterance list --as Nova --after 2 --wait --timeout 2 > /dev/null; check 3 $? "a wait with nothing new times out with exit 3"

# Two tiers: the voice agent hands off, the orchestrator works, the result lands in the voice agent's inbox.
next=$("$B" inbox list --as Atlas | grep -o '"next": [0-9]*' | grep -o '[0-9]*$')
"$B" handoff post "Fix the flaky login test." --as Atlas --utterance 2 > /dev/null; check 0 $? "voice agent posts a handoff"
"$B" handoff list --wait --timeout 5 | grep -q '"id": "h1"'; check 0 $? "orchestrator's wait sees the open handoff"
"$B" handoff patch h1 --status working > /dev/null; check 0 $? "orchestrator claims it"
"$B" handoff patch h1 --status done > /dev/null; check 1 $? "closing without a spoken result is refused"
"$B" inbox list --as Atlas --after "$next" --wait --timeout 5 > "$BSPEAK_HOME/inbox.json" & inboxer=$!
"$B" handoff patch h1 --status done --note "Fixed. It was racing the session refresh." > /dev/null
wait $inboxer; check 0 $? "voice agent's inbox wakes on handoff updates"
grep -q '"kind": "handoff"' "$BSPEAK_HOME/inbox.json"; check 0 $? "the inbox item is the handoff"
grep -q "\"lastHeard\": " "$BSPEAK_HOME/inbox.json"; check 0 $? "the inbox says who was heard last"
"$B" brief get --as Atlas | grep -q "You: Atlas"; check 0 $? "brief shows who you are"
"$B" room tui --once | grep -q "handed off: Fix the flaky login test"; check 0 $? "room view shows who is here and what happened"

# Volume and voices, as an agent would change them when asked.
"$B" volume put 60 | grep -q '"volume": 60'; check 0 $? "volume can be set"
"$B" volume put down | grep -q '"volume": 45'; check 0 $? "volume steps down"
"$B" volume put 150 > /dev/null 2>&1; check 2 $? "out-of-range volume is refused"
"$B" voice list | grep -q '"usedBy": "Atlas"'; check 0 $? "voice list shows who uses which voice"
nova_voice=$("$B" voice list | grep -B1 '"usedBy": "Nova"' | grep -o '"name": "[^"]*"' | cut -d'"' -f4)
"$B" participant patch Atlas --voice "$nova_voice" > /dev/null; check 1 $? "a voice someone else uses is refused"
free_voice=$("$B" voice list | grep -B1 '"usedBy": null' | grep -o '"name": "[^"]*"' | head -1 | cut -d'"' -f4)
"$B" participant patch Atlas --voice "$free_voice" | grep -q "\"voice\": \"$free_voice\""; check 0 $? "an agent can switch to a free voice"

# Hands up: agents raise a hand and wait to be called on; direct replies skip the line.
"$B" utterance post "Hands up." > /dev/null
"$B" turns get | grep -q '"mode": "hands-up"'; check 0 $? "saying hands up switches the room"
"$B" speech post "One thing on the schema." --as Nova --wait --timeout 20 > "$BSPEAK_HOME/hand.json"; check 0 $? "speech post --wait returns at once for a raised hand"
grep -q '"handUp": true' "$BSPEAK_HOME/hand.json"; check 0 $? "the speech is a raised hand"
hand=$(grep -o '"id": "s[0-9]*"' "$BSPEAK_HOME/hand.json" | cut -d'"' -f4)
"$B" speech post "Another thing." --as Nova > /dev/null; check 1 $? "a second hand is refused (hand-already-up)"
"$B" speech patch "$hand" "Schema is settled, but one thing on naming." --as Nova | grep -q "naming"; check 0 $? "a raised hand can be revised"
"$B" utterance post "Atlas, what is the build status?" > /dev/null
"$B" turns get | grep -q "\"speechId\": \"$hand\""; check 0 $? "hands stay up when you say something new"
uid=$("$B" utterance list --as Atlas --after 0 | grep -o '"id": [0-9]*' | tail -1 | grep -o '[0-9]*$')
"$B" speech post "Green." --as Atlas --reply-to "$uid" | grep -q '"handUp": false'; check 0 $? "a direct reply skips the line"
"$B" room tui --once | grep -q "hand up"; check 0 $? "room view shows the raised hand"
"$B" utterance post "Nova, go ahead." > /dev/null
"$B" speech get "$hand" --wait --timeout 20 > "$BSPEAK_HOME/called.json"; check 0 $? "calling on a hand plays it"
grep -q "naming" "$BSPEAK_HOME/called.json"; check 0 $? "it plays the latest text"
"$B" turns put open | grep -q '"mode": "open"'; check 0 $? "back to an open floor"

# The host stops itself once the room has been empty for the grace period (2 s in this config).
pid=$(hostpid)
"$B" participant delete Nova > /dev/null; check 0 $? "Nova leaves"
"$B" participant delete Atlas > /dev/null; check 0 $? "the last agent leaves"
"$B" participant post --name Atlas > /dev/null; check 0 $? "Atlas rejoins within the grace period"
sleep 4
[ -n "$pid" ] && [ "$(hostpid)" = "$pid" ]; check 0 $? "a rejoin keeps the same host alive"
"$B" participant delete Atlas > /dev/null; check 0 $? "the last agent leaves again"
for _ in $(seq 1 50); do [ -f "$BSPEAK_HOME/host.json" ] || break; sleep 0.2; done
[ ! -f "$BSPEAK_HOME/host.json" ]; check 0 $? "the host stops once the room is empty"
log_has "$BSPEAK_HOME/host.log" "room is empty; stopping"; check 0 $? "host.log says why it stopped"
[ -f "$BSPEAK_HOME/host.json" ] && "$B" host delete > /dev/null # only if it failed to stop by itself

# A room on another machine, simulated with two profiles: one runs a host in network mode, the other only
# reaches it through BSPEAK_ROOM. The client must never start a host of its own.
NET="$BSPEAK_HOME-net"; CLIENT="$BSPEAK_HOME-client"
mkdir -p "$NET" "$CLIENT"
NP=$((40000 + $$ % 7000))
# Discovery on its own UDP port (never 47474), set on both sides: a network host already running on this machine
# holds 47474, and smoke must neither fail because of it nor disturb it.
DP=$((NP + 1))
cat > "$NET/config.json" <<JSON
{ "audio": { "enabled": false }, "updates": { "check": false }, "host": { "discoveryPort": $DP }, "room": { "name": "SmokeRoom", "shutdownWhenEmptySeconds": 0 } }
JSON
echo "{ \"audio\": { \"enabled\": false }, \"updates\": { \"check\": false }, \"client\": { \"discoveryPort\": $DP } }" > "$CLIENT/config.json"
# serve is the old name for host post --foreground, and still works.
(BSPEAK_HOME="$NET" "$B" serve --no-audio --network --port "$NP" > "$NET/serve.out" 2>&1 &)
for _ in $(seq 1 100); do [ -f "$NET/host.json" ] && break; sleep 0.2; done
log_has "$NET/host.log" "NO AUTHENTICATION"; check 0 $? "network mode warns that there is no authentication"
remote() { BSPEAK_HOME="$CLIENT" BSPEAK_ROOM="$1" "$B" "${@:2}"; }
remote "127.0.0.1:$NP" participant post --name Atlas > /dev/null; check 0 $? "a client profile joins a remote room by host:port"
remote "127.0.0.1:$NP" speech post "Hello from far away." --as Atlas --wait | grep -q '"state": "finished"'; check 0 $? "a remote agent speaks"
remote "127.0.0.1:$NP" utterance post "Atlas, are you there?" > /dev/null
remote "127.0.0.1:$NP" utterance list --as Atlas --after 0 | grep -q "are you there"; check 0 $? "a remote agent reads what was said"
BSPEAK_HOME="$CLIENT" "$B" --room "127.0.0.1:$NP" participant list | grep -q '"Atlas"'; check 0 $? "--room works like BSPEAK_ROOM"
remote "127.0.0.1:1" participant list > /dev/null; check 5 $? "an unreachable remote room is exit 5"
[ ! -f "$CLIENT/host.json" ] && [ ! -f "$CLIENT/host.log" ]; check 0 $? "the client profile never started a host"
! grep -q "discovery is off" "$NET/host.log"; check 0 $? "the network host answers discovery on UDP $DP"
"$B" room list --timeout 2 --discovery-port "$DP" | grep -q "\"port\": $NP"; check 0 $? "room list --discovery-port finds the room on the network"
BSPEAK_HOME="$CLIENT" "$B" room list --timeout 2 | grep -q "\"port\": $NP"; check 0 $? "room list finds it through client.discoveryPort"
remote SmokeRoom participant list | grep -q '"Atlas"'; check 0 $? "a client finds the room by its name"
lan=$(remote "127.0.0.1:$NP" host get | tr -d '\r\n ' | grep -o '"addresses":\["[^"]*' | cut -d'"' -f4)
if [ -n "$lan" ]; then
  remote "$lan:$NP" host delete > /dev/null; check 1 $? "host delete from a non-loopback address ($lan) is refused"
else
  echo "skip host delete over the LAN: this machine has no LAN address"
fi
BSPEAK_HOME="$NET" "$B" host delete > /dev/null; check 0 $? "the host's own machine stops it"
for _ in $(seq 1 50); do [ -f "$NET/host.json" ] || break; sleep 0.2; done
[ ! -f "$NET/host.json" ]; check 0 $? "the network host stopped"

# The same host, started local and shared while it runs, then local again.
BSPEAK_HOME="$NET" "$B" host post | grep -q "\"enabled\": false"; check 0 $? "host post starts a background host, local until shared, and returns"
netpid=$(BSPEAK_HOME="$NET" hostpid)
warned=$(grep -c "NO AUTHENTICATION" "$NET/host.log")
echo "     host get network, before sharing: $(BSPEAK_HOME="$NET" "$B" host get | tr -d '\r\n' | grep -o '"network": {[^}]*}' | tr -s ' ')"
remote "127.0.0.1:$NP" participant list > /dev/null; check 5 $? "a local room cannot be reached on the network port"
BSPEAK_HOME="$NET" "$B" host post --network --port "$NP" | grep -q '"enabled": true'; check 0 $? "host post --network shares a running local host"
[ "$(BSPEAK_HOME="$NET" hostpid)" = "$netpid" ]; check 0 $? "sharing it kept the same host"
echo "     host get network, while shared:   $(BSPEAK_HOME="$NET" "$B" host get | tr -d '\r\n' | grep -o '"network": {[^}]*}' | tr -s ' ')"
for _ in $(seq 1 50); do [ "$(grep -c "NO AUTHENTICATION" "$NET/host.log")" -gt "$warned" ] && break; sleep 0.2; done
[ "$(grep -c "NO AUTHENTICATION" "$NET/host.log")" -gt "$warned" ]; check 0 $? "sharing at runtime warns that there is no authentication"
remote "127.0.0.1:$NP" participant post --name Atlas > /dev/null; check 0 $? "a remote client joins the room shared at runtime"
BSPEAK_HOME="$NET" "$B" room tui --once | grep -q "shared as SmokeRoom"; check 0 $? "room view shows the room is shared"
remote "127.0.0.1:$NP" utterance list --as Atlas --after 0 --wait --timeout 40 > /dev/null & netwaiter=$!
sleep 1
BSPEAK_HOME="$NET" "$B" host patch --network off | grep -q '"enabled": false'; check 0 $? "host patch --network off stops sharing"
wait $netwaiter; check 5 $? "a remote wait in progress ends with exit 5 when sharing stops"
remote "127.0.0.1:$NP" participant list > /dev/null; check 5 $? "after sharing stops, the remote client gets exit 5"
! BSPEAK_HOME="$NET" "$B" room tui --once | grep -q "shared as"; check 0 $? "room view shows the room is local again"
BSPEAK_HOME="$NET" "$B" participant list | grep -q '"Atlas"'; check 0 $? "the remote agent stays in the room until it leaves or times out"
BSPEAK_HOME="$NET" "$B" host patch --network on --port "$NP" | grep -q '"enabled": true'; check 0 $? "host patch --network on shares it again"
remote "127.0.0.1:$NP" participant post --name Vega > /dev/null; check 0 $? "a remote client joins after host patch --network on"
if [ -n "$lan" ]; then
  remote "$lan:$NP" host patch --network off > /dev/null; check 1 $? "host patch from a non-loopback address ($lan) is refused"
  remote "$lan:$NP" host get | grep -q '"enabled": true'; check 0 $? "the refused request left the room shared"
else
  echo "skip host patch over the LAN: this machine has no LAN address"
fi
BSPEAK_HOME="$NET" "$B" host delete > /dev/null; check 0 $? "the host's own machine stops the shared host"
for _ in $(seq 1 50); do [ -f "$NET/host.json" ] || break; sleep 0.2; done
[ ! -f "$NET/host.json" ]; check 0 $? "the host shared at runtime stopped"
rm -rf "$NET" "$CLIENT"
rm -rf "$BSPEAK_HOME"
exit $fail
