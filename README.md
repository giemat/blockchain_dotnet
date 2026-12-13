# AssetChain: billiard table reservations

A system for the rental of billiard tables. The club issues a reservation for a table and a time slot. The owner can give the reservation to a different person. The owner redeems the reservation at the start of the game. The system implements path A of the project requirements: an own distributed system with three independent nodes.

Each reservation (asset) has `uuid`, `owner`, `status` (`ACTIVE` or `REDEEMED`), `table`, `slot` and `price`.

| Operation | Meaning | Signer |
|-----------|---------|--------|
| `ISSUE` | The club books a table and a time slot for a user | `club` |
| `TRANSFER` | The owner gives the reservation to a different user | current owner |
| `REDEEM` | The owner starts the game. The reservation cannot be used again | current owner |

Domain rules:

- Only the user `club` can issue a reservation. Register `club` first. The first user who registers the name `club` is the club.
- `table` and `slot` are necessary for `ISSUE`.
- A table can have only one `ACTIVE` reservation for the same slot. The slot is compared as text, for example `2026-12-20 18:00-20:00`.

## Architecture

| Part | Path | Function |
|------|------|----------|
| Node | `src/AssetChain.Node` | HTTP server. Three processes (A, B, C), each with its own data file `data/<node>/state.json`. The nodes use Raft consensus (leader election, log replication, majority commit, pre-vote). |
| Core | `src/AssetChain.Core` | Operation format, ECDSA P-256 signatures and the deterministic state machine (`Ledger`). |
| Client | `src/AssetChain.Cli`, wrapper `./ac` | Main interface (CLI). Keeps the private keys in `./wallet` on the client side. Signs the operations. |
| Panel | `src/AssetChain.Ui`, wrapper `./ui` | Web panel on http://127.0.0.1:8080. It runs `./ac` for each operation, so the keys stay in `./wallet`. It reads the state of each node through a proxy. |
| Verifier | `src/AssetChain.Verifier`, wrapper `./verify` | Independent program. Reads the node data files directly, checks every signature and calculates the state again. It does not use the nodes or the client. |

Each operation contains a unique `opId`, the signer (`from`), the target (`to`), `prev` and, for `ISSUE`, `table`, `slot` and `price`. `prev` is the id of the last operation on the asset. The signature covers all of these fields. All nodes apply the same committed log in the same order, so all nodes get the same state.

## Requirements

- .NET 8 SDK
- bash
- `jq` (only for the examples that use it)

The project uses no NuGet packages.

## Start

```bash
scripts/cluster.sh reset      # clean state: stops the nodes, deletes data/, wallet/ and run/
scripts/cluster.sh start      # builds the solution if necessary and starts nodes A, B, C on ports 5001, 5002, 5003
./ac status                   # role, term, leader and commit index of each node
./ac register club            # the club, the only user that can issue reservations
./ac register alice           # makes a key in wallet/alice.pem and registers the user
./ac register bob
./ac register charlie
```

Other commands: `scripts/cluster.sh stop`, `stop-node A`, `start-node A`, `logs A`.

## Web panel

```bash
scripts/cluster.sh start
./ui                          # http://127.0.0.1:8080
```

The panel has these parts:

- Header: the state of each node (UP or DOWN, Raft role, term, commit index, leader, blocked nodes) and the buttons stop, start, cut off (partition) and connect (heal).
- Users: register a user. Add `club` first.
- Book a table: owner, label, table 1-8, day, time from and to, price.
- Transfer / start the game: signature with the key of the owner, without a signature, or with the key of a different user. You can save the operation to `<name>.op.json` and send it or only prepare it.
- Saved operations: send one operation again (replay), or send the selected operations at the same time (conflict).
- Tables: the active reservations of each table.
- Reservations on each node: a yellow row shows that the nodes do not agree. Click a row to see the history.
- Results: the result of each operation and the full output of `./ac`.

The panel accepts only the commands `register`, `issue`, `transfer`, `redeem`, `submit`, `partition` and `heal`, and only arguments without `/`.

## Automatic test of T1-T14

```bash
scripts/e2e-test.sh
```

The script starts from a clean state, does all the tests and the club rules, and prints `PASS` or `FAIL` for each check. The last line is `ALL TESTS PASSED` if all checks pass.

## Client commands

```
./ac register <name>
./ac issue <owner> --table 3 --slot "2026-12-20 18:00-20:00" [--price 40] [--label A1]
                                         # signed by 'club'; the label is a local name for the uuid
./ac transfer <asset> <from> <to>
./ac redeem <asset> <owner>
    --sign-as <user>   sign with the key of another user
    --unsigned         send without a signature
    --save <file>      save the exact operation and signature
    --no-send          only sign and save
./ac submit <file>                       # send a saved operation again
./ac show <asset> | owner <asset> | history <asset> | assets | users | keys | status
./ac partition "A|B,C" | heal
--node A|B|C                             # send the request to this node only
```

Each operation prints `RESULT: SUCCESS` or `RESULT: REJECTED - <reason>`, then the state of the asset. The exit code is 0 for SUCCESS and 2 for REJECTED.

## Manual demonstration (T1-T14)

Start the system as in [Start](#start). In the commands below, `$SLOT` is a time slot, for example `SLOT="2026-12-20 18:00-20:00"`. Each test can also be done in the web panel.

| Test | Commands | Expected result |
|------|----------|-----------------|
| T1 | `./ac issue alice --label A1 --table 1 --slot "$SLOT"` | SUCCESS, `owner=alice status=ACTIVE` |
| T2 | `./ac owner A1` | `owner: alice` |
| T3 | `./ac transfer A1 alice bob` | SUCCESS, `owner=bob status=ACTIVE` |
| T4 | `./ac transfer A1 charlie charlie`, then `./ac transfer A1 bob charlie --sign-as charlie` | both REJECTED, `owner=bob status=ACTIVE` |
| T5 | `./ac redeem A1 bob` | SUCCESS, `owner=bob status=REDEEMED` |
| T6 | `./ac redeem A1 bob`, then `./ac transfer A1 bob charlie` | both REJECTED, `owner=bob status=REDEEMED` |
| T7 | `./ac issue alice --label A2 --table 2 --slot "$SLOT"`, `./ac keys`, `./ac transfer A2 alice bob --unsigned`, `./ac transfer A2 alice bob --sign-as charlie`, `./ac transfer A2 alice bob --save t7.op.json` | the first two are REJECTED and A2 stays with alice; the last is SUCCESS and A2 belongs to bob |
| T8 | `./ac submit t7.op.json` | REJECTED (replay), A2 belongs to bob |
| T9 | `./ac issue alice --label A3 --table 3 --slot "$SLOT"`, `./ac transfer A3 alice bob`, `./ac transfer A3 bob charlie`, `./ac redeem A3 charlie`, `./ac history A3` | 4 entries in the correct sequence, `owner=charlie status=REDEEMED` |
| T10 | `scripts/cluster.sh stop`, then `./verify data/A data/B data/C --asset A3` | `VERIFIED STATE ... owner=charlie status=REDEEMED table=3 ...` from each node file. Then `scripts/cluster.sh start`. |
| T11 | `./ac issue alice --label A4 --table 4 --slot "$SLOT" --node A`, `./ac transfer A4 alice bob --node A`, `./ac show A4 --node B`, `./ac show A4 --node C` | B and C show `owner=bob status=ACTIVE` |
| T12 | `scripts/cluster.sh stop-node A`, `./ac transfer A4 bob charlie --node B`, `./ac show A4 --node C`, `scripts/cluster.sh start-node A`, `./ac show A4 --node A` | the transfer is SUCCESS; after the restart, A shows `owner=charlie status=ACTIVE` |
| T13 | `./ac issue alice --label A5 --table 5 --slot "$SLOT"`, `./ac transfer A5 alice bob --save t1.op.json --no-send`, `./ac transfer A5 alice charlie --save t2.op.json --no-send`, then send both at the same time: `./ac submit t1.op.json --node A & ./ac submit t2.op.json --node B; wait` | one SUCCESS and one REJECTED; `./ac show A5 --node A/B/C` show the same owner |
| T14 | `./ac issue alice --label A6 --table 6 --slot "$SLOT"`, prepare `t1`/`t2` for A6 as in T13, `./ac partition "A\|B,C"`, wait 3 s, `./ac submit t1.op.json --node A`, `./ac submit t2.op.json --node B`, `./ac heal`, `./ac show A6 --node A/B/C` | A refuses T1 (no majority); B accepts T2. After `heal`, all nodes show `owner=charlie` |

## How the system meets R1-R14

| Requirement | Solution |
|-------------|----------|
| R1-R3, R5 | `Ledger.Apply` in `src/AssetChain.Core/Ledger.cs`. The asset id is a client-generated UUID. A duplicate id is rejected. Only `club` can issue, and a table cannot have two active reservations for the same slot (`Ledger.cs:57-59`). |
| R4, R6 | `Ledger.Validate` rejects an operation if the signer is not the owner or if the asset is not `ACTIVE`. A rejected operation does not change the state. |
| R7 | The private keys are only in `./wallet/<user>.pem` on the client side. The nodes store only the public keys. `Ledger.Validate` checks the ECDSA signature with the public key of the current owner (`src/AssetChain.Core/Ledger.cs:67`). |
| R8 | Each operation has a unique signed `opId`. An `opId` that was already executed is rejected (`Ledger.cs:39`). The signed `prev` field also makes an old operation invalid after the asset changes (`Ledger.cs:68`). |
| R9 | Each node keeps the history of each asset with type, asset id, from, to, opId and a hash chain value (`./ac history`). |
| R10 | `./verify` reads the replicated log files of the nodes when the nodes are stopped. It checks all signatures, calculates the state and the hash chain again, and compares the result from each node. |
| R11 | Each node has its own `data/<node>/state.json`. An operation is committed only after a majority (2 of 3) of nodes store it. |
| R12 | If one node stops, the other two elect a leader and continue. A follower sends client requests to the leader. A node that starts again gets the missing log entries from the leader automatically. |
| R13 | The leader puts all operations in one log sequence. The first operation in the log changes the owner. The second one is then invalid (`sender is not the current owner`) and every node rejects it in the same way. |
| R14 | Raft prefers consistency. Only the side with a majority can commit. The minority side refuses operations. After the partition heals, the minority node receives the leader log, removes its uncommitted entries and gets the same state. Pre-vote prevents a disruption of the cluster by the node that was isolated. |

Responsibility: all mechanisms (signatures, replay protection, replication, consensus and conflict resolution) are in the code of this project. The system uses no external infrastructure.

## Network partition

`./ac partition "A|B,C"` tells each node to drop all Raft messages to and from the nodes in the other group. Client requests to each node still work. `./ac heal` removes the partition.
