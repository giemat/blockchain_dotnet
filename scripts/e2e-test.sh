#!/usr/bin/env bash
# Automatic run of the tests T1-T14 from the project requirements, from a clean state.
set -uo pipefail
cd "$(dirname "$0")/.."
FAILS=0
SLOT="2026-12-20 18:00-20:00"

step() { echo; echo "=== $*"; }
check() { if "$@"; then echo "  PASS: $*"; else echo "  FAIL: $*"; FAILS=$((FAILS + 1)); fi; }
ok() { ./ac "$@"; [[ $? -eq 0 ]]; }
rejected() { ./ac "$@"; [[ $? -eq 2 ]]; }
state() { ./ac show "$1" ${4:+--node $4} | grep -q "owner=$2 status=$3"; }
wait_state() { for _ in $(seq 1 40); do state "$@" && return 0; sleep 0.5; done; return 1; }

scripts/cluster.sh reset
scripts/cluster.sh build >/dev/null
scripts/cluster.sh start
sleep 5

step "users"
for u in club alice bob charlie; do check ok register $u; done

step "T1 issue"
check ok issue alice --label A1 --table 1 --slot "$SLOT"
check state A1 alice ACTIVE

step "T2 owner"
check bash -c "./ac owner A1 | grep -qx 'owner: alice'"

step "T3 transfer"
check ok transfer A1 alice bob
check state A1 bob ACTIVE

step "T4 transfer by other user"
check rejected transfer A1 charlie charlie
check rejected transfer A1 bob charlie --sign-as charlie
check state A1 bob ACTIVE

step "T5 redeem"
check ok redeem A1 bob
check state A1 bob REDEEMED

step "T6 redeem again and transfer"
check rejected redeem A1 bob
check state A1 bob REDEEMED
check rejected transfer A1 bob charlie
check state A1 bob REDEEMED

step "T7 signatures"
check ok issue alice --label A2 --table 2 --slot "$SLOT"
check ./ac keys
check rejected transfer A2 alice bob --unsigned
check state A2 alice ACTIVE
check rejected transfer A2 alice bob --sign-as charlie
check state A2 alice ACTIVE
check ok transfer A2 alice bob --save t7.op.json
check state A2 bob ACTIVE

step "T8 replay"
check rejected submit t7.op.json
check state A2 bob ACTIVE

step "T9 history"
check ok issue alice --label A3 --table 3 --slot "$SLOT"
check ok transfer A3 alice bob
check ok transfer A3 bob charlie
check ok redeem A3 charlie
./ac history A3
check bash -c "./ac history A3 | grep -E '^[1-4] ' | awk '{print \$2}' | tr '\n' ' ' | grep -qx 'ISSUE TRANSFER TRANSFER REDEEM '"
check state A3 charlie REDEEMED


step "club rules"
check rejected issue alice --table 1 --slot "$SLOT" --sign-as alice
check rejected issue alice --table 2 --slot "$SLOT"
check rejected issue alice --slot "$SLOT"
check ok issue bob --table 1 --slot "2026-12-20 20:00-22:00" --price 40 --label B1
check bash -c "./ac show B1 | grep -q 'table=1 slot=\"2026-12-20 20:00-22:00\" price=40'"
step "T10 independent verification (nodes stopped)"
scripts/cluster.sh stop
./verify data/A data/B data/C --asset A3
check bash -c "./verify data/A data/B data/C --asset A3 | grep -q 'ALL SOURCES AGREE ON ASSET STATE: charlie/REDEEMED'"
scripts/cluster.sh start
sleep 5

step "T11 replication"
check ok issue alice --label A4 --table 4 --slot "$SLOT" --node A
check ok transfer A4 alice bob --node A
check wait_state A4 bob ACTIVE B
check wait_state A4 bob ACTIVE C

step "T12 node A failure"
scripts/cluster.sh stop-node A
check ok transfer A4 bob charlie --node B
check wait_state A4 charlie ACTIVE C
scripts/cluster.sh start-node A
check wait_state A4 charlie ACTIVE A
check wait_state A4 charlie ACTIVE B

step "T13 conflicting operations"
check ok issue alice --label A5 --table 5 --slot "$SLOT"
./ac transfer A5 alice bob --save t13-1.op.json --no-send
./ac transfer A5 alice charlie --save t13-2.op.json --no-send
./ac submit t13-1.op.json --node A > t13-1.out & P1=$!
./ac submit t13-2.op.json --node B > t13-2.out & P2=$!
wait $P1; R1=$?; wait $P2; R2=$?
cat t13-1.out t13-2.out
check test $((R1 == 0 ? 1 : 0)) -ne $((R2 == 0 ? 1 : 0))
OWNER=$([[ $R1 -eq 0 ]] && echo bob || echo charlie)
for n in A B C; do check wait_state A5 $OWNER ACTIVE $n; done

step "T14 partition A | B,C"
check ok issue alice --label A6 --table 6 --slot "$SLOT"
for n in A B C; do check wait_state A6 alice ACTIVE $n; done
./ac transfer A6 alice bob --save t14-1.op.json --no-send
./ac transfer A6 alice charlie --save t14-2.op.json --no-send
./ac partition "A|B,C"
sleep 4
./ac submit t14-1.op.json --node A; echo "  T1 exit code $?"
./ac submit t14-2.op.json --node B; echo "  T2 exit code $?"
./ac status
./ac heal
owners() { for n in A B C; do ./ac show A6 --node $n | grep -o 'owner=[a-z]*'; done; }
for _ in $(seq 1 30); do [[ $(owners | sort -u | wc -l) -eq 1 && $(owners | wc -l) -eq 3 ]] && break; sleep 1; done
./ac status
OWNERS=$(owners | sort -u)
echo "  owners after heal: $OWNERS"
check test "$(echo "$OWNERS" | wc -l)" -eq 1
check bash -c "./verify data/A data/B data/C --asset A6 | tail -1 | grep -q 'ALL SOURCES AGREE'"

rm -f t13-*.out
echo
if [[ $FAILS -eq 0 ]]; then echo "ALL TESTS PASSED"; else echo "$FAILS CHECKS FAILED"; exit 1; fi
