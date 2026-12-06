# Architecture

Back From The Grave is a BepInEx plugin that adds online co-op to Graveyard Keeper. It uses Steam lobbies for discovery, Steam P2P for transport, and Harmony patches to observe or redirect game behavior.

Each participant runs a complete local copy of the game world. Two-player is the
primary tested topology. Lobbies and several per-peer systems support up to four
players, but 3-4 player gameplay is experimental because some dialogue, cutscene,
work-indicator, and action-presentation paths still assume one primary remote
participant.

## Support boundaries

- Local-network discovery advertises Steam lobby metadata. Joining and gameplay
  still require Steam and use Steam P2P; direct-IP and non-Steam LAN transport are
  not implemented.
- The current session host validates and orders shared operations and persists the
  canonical campaign state. Any admitted player may start, advance, or finish
  shared progression. If the original host leaves, the session ends because live
  authority migration is not implemented, even if Steam lobby ownership moves.
- Joining clients receive the host save for initial convergence. Runtime world
  synchronization uses subsystem events and bounded snapshots; it cannot serialize
  and restore the entire live map on demand.
- Active WorldGameObject state is reconciled through budgeted baselines and deltas.
  Spawns, replacements, transforms, activation, and destruction also have explicit
  messages. A missing snapshot entry is not considered a deletion because the
  object may only be unloaded or inactive.
- Destruction has no durable tombstone/epoch replay yet. If an explicit destruction
  event is missed, absence from a later WGO baseline will not repair it; rejoining
  from the host save is the current recovery path.

## Runtime overview

```text
Graveyard Keeper
       │
       │ game methods and events
       ▼
Harmony patches
       │
       │ local actions
       ▼
Synchronization modules
       │
       │ binary messages
       ▼
SteamP2PManager ───────────────► Remote peers
       ▲                              │
       └──────────────────────────────┘
              received state
```

Harmony patches are the integration layer. They detect actions such as crafting, dialogue, quest changes, object replacement, and combat. The matching synchronization module serializes the relevant state and sends it to the relevant peers.

On receipt, the remote module validates the message and applies it to its own game world.

## Host and client responsibilities

The current session host coordinates:

- The Steam lobby and session settings.
- The selected save used to start the session.
- Validation and ordering of canonical story and shared-world operations.
- Persistence and distribution of the resulting canonical campaign state.

Every admitted player owns or controls:

- Their local player input and presentation.
- Their Steam-ID-keyed character state, including inventory, stats, buffs,
  equipment, cosmetics, and position.
- Requests for shared interactions that they initiate.

Any admitted player can start conversations, quests, cutscenes, crafting, and
world interactions, and another player can continue or finish the same shared
progression. For state that must have one authoritative result, the initiator
sends a request to the current session host. The host validates and orders it,
persists the canonical result, and broadcasts that result. The presence of a
request path does not by itself mean every base-game or DLC script side effect has
been campaign-certified.

### Actor-operation contract

Authoritative gameplay operations use one transport-neutral metadata contract.
Its bounded version-1 envelope contains the acting Steam ID, the host-owned
application-session epoch, a nonzero operation ID, an optional parent operation,
the exact nonzero campaign and acting-character revisions expected by the
initiator, and an exact trigger identity. That identity combines a canonical
versioned handler token such as `inventory.personal-use:v1` with the SHA-256
digest of the handler's canonical producer tuple. Different catalog entries,
entities, transitions/effects, or canonical targets therefore remain distinct
even when they use the same handler. Raw script text, display strings, and payload
values do not become authority by appearing in this field; the host re-resolves
the producer tuple from the typed payload before comparing its digest.

Decoded metadata is not an execution context. Authority admission is deliberately
two-stage:

1. Validate the envelope and bind its actor to the authenticated sender and its
   epoch to the current application session. This produces an immutable identity
   scope only.
2. Look up the operation receipt using that identity before checking revisions.
   An exact retry can therefore return its original result after a successful
   operation advanced state. Only a new operation rechecks the still-current
   epoch and proceeds to exact parent, trigger-identity, campaign-revision, and
   character-revision checks. The immutable execution-context factory is internal
   to the receipt/admission gate, not a public authorization shortcut.

`ActorOperationReceiptGate` provides that transport-neutral admission and replay
primitive. A receipt is keyed by the exact application epoch, actor Steam ID, and
operation ID, while separate fingerprints bind the complete metadata, request
payload, and committed result. Exact committed retries replay their prior result;
changed reuse conflicts, concurrent duplicates report busy, and an operation whose
outcome cannot be proven is retained as indeterminate instead of being executed
again. New handlers run in a serialized lane, revalidate authority and both heads
around execution, and snapshot export refuses both an outstanding live lease and
a mutation in flight. Authority resolution cannot inspect the ambient operation
context or re-enter a mutating gate API. Bounded total and per-actor capacities
fail closed and never evict receipt evidence to make room.

That key makes the current exact replay guarantee application-session scoped. An
imported receipt from epoch E1 cannot authenticate as a retry after a restart has
created E2, and rewriting the envelope for E2 creates a different key. Durable
restart/reconnect idempotency therefore still requires a persistence-scoped
semantic operation ID or authoritative reconciliation path in addition to atomic
mutation-and-receipt checkpointing.

The host creates the application epoch for the exact lobby/owner/account/role
binding and publishes its canonical Steam ID beside that epoch. Clients accept
the pair only while the Steam owner remains stable across both reads and the
published Steam ID exactly equals that authenticated owner. Steam lobby data
retained from a departed owner therefore cannot be rebound to a successor as if
the successor authored the old epoch. The host clears both fields before a normal
leave when it still owns the lobby; an ownership transfer still fails closed on
the embedded publisher mismatch. The epoch is not the diagnostic log session ID
or a peer-local reliable-transport nonce.
Initial client admission waits through a bounded metadata window without exposing
application or gameplay callbacks. It freezes two equal snapshots of the exact
supported roster, then prepares structural character handles while repeatedly
checking compatibility under the same host and epoch. Any transiently missing
owner/session or peer-compatibility evidence consumes the same bounded retry
window against that exact host and roster. A different nonzero owner, a remote
membership lifecycle callback, a changed member/epoch, or timeout rejects the
attempt; only the exact local `Entered` callback is benign while the roster is
frozen. A minted registry handle is globally resolvable structural identity, not
private authorization or an atomic admission commit. Compatibility membership,
`OnPeerEnteredLobby`, remote reliable-transport/application dispatch, the
compatibility hello, and lobby/gameplay callbacks remain withheld until the exact
host, epoch, frozen roster, and every peer's metadata pass the final recheck.
Normal failed-lobby teardown invalidates the prepared session bindings.

Raw Steam P2P session acceptance is also not application admission. Before RNET
can create peer state or dispatch an application message, an unvalidated current
member is restricted to the native compatibility Hello received by the host. On
a client, the only bootstrap exception is a bounded native `LobbyKick` from the
exact current owner; malformed, oversized, or trailing payloads fail closed.
Future members pass the same compatibility gate before transport/gameplay
publication.
Inventory checkpoint numbers, chest revisions, craft leases, trade revisions,
save hashes, and player-parity counters are also not durable campaign or
character revisions. The gate consumes independently resolved authoritative
heads; it does not turn those feature-local counters into durable heads. Its
bounded export/import model is a validated DTO, not crash-atomic storage. Each
production adapter still has to route its mutation through the gate and the
later checkpoint layer must commit the mutation, durable heads, and receipt
together.

### Character identity and live resolution

An admitted participant is identified by a canonical `SteamIdCharacterHandle`.
The handle contains only the Steam ID: it does not retain a save object, player
`WorldGameObject`, inventory, transport peer, session generation, or remote
avatar. `SteamLobbyManager` creates the current binding only after lobby
compatibility admission. World/presentation startup can resolve that admission
but cannot create one, and authoritative lobby leave/kick invalidates it before
feature cleanup can run a stale peer callback.

`CharacterHandleContinuation` carries the exact lobby and admission generation
for nested or delayed work. Resuming it after a leave, rejoin, session rotation,
or account change fails closed. It is identity propagation, not authority: it is
repeatable and does not provide a durable character revision, receipt,
at-most-once execution, or main-thread scheduling.

`CharacterActorContext` additionally binds that continuation to the originating
thread for actor-sensitive call stacks and delayed callbacks. Its scope permits
same-character nesting, rejects cross-character or cross-thread use, and unwinds
through exceptions without silently selecting another player. One-shot delayed
receipt completion also re-enters the captured actor before completing. This
binding preserves who an existing callback belongs to; it does not define when
the callback is scheduled, replayed, resumed, or presented. Those script and
presentation semantics remain unfinished in the shared-story-runtime phase of
`1.3.0`; they are required for its complete two-to-four-player story goal.

Live dialogue-menu authorization follows the same rule. Options are bound to the
authenticated menu owner's Steam ID, a nonzero generation allocated by that
owner, and an immutable ordered answer-ID snapshot. A received choice must echo
that owner and generation and match the exact choosing admission, live GUI
instance, option objects, and full snapshot before any GUI or script callback can
run. The grant is claimed before re-entrant code; duplicates, stale lifetimes,
owner collisions, malformed/truncated/trailing payloads, and changed snapshots
fail closed. If the real game menu opens before its Options packet arrives, it is
retained only as a non-selectable generation-zero candidate and can be bound by
the matching authenticated packet. In a three-or-four-player causal race, a
Choice that reaches an observer before its owner's Options is likewise retained
only as a bounded, non-executable candidate bound to the exact current owner and
chooser admissions; it can run only after the matching generation and complete
ordered snapshot arrive. Conflicting candidates fail closed.

Deferred NPC/cutscene choices retain the exact owner admission, generation,
choosing admission, and snapshot separately. The deferred lane remains attached
to the player whose menu/script created it, while the eventual shared continuation
runs under the different player who actually chose when that admission is still
current. A synchronized local click mirrors vanilla's pickable/opacity guards
before claiming the menu, enters that exact local actor before vanilla charges or
rewards the option, and keeps the scope through its nested menu callback. A
received peer choice validates the same exact option but invokes only the shared
menu continuation; it never re-runs `MultiAnswerOptionGUI`'s
`MainGame.me.player` price/reward mutations on an observer. Authoritative
revalidation of chooser-specific eligibility and peer-keyed multi-dialogue
scheduling, ordering, replay, resumption, cancellation, and presentation remain
later command/script work.

Only the current local handle can resolve a live player object, and the resolver
also verifies the currently signed-in Steam account and the registered local
player. A remote handle never resolves `OnlineCoopManager`'s remote avatar. That
avatar is a visual/session projection of another person's character; the other
person's inventory, stats, buffs, resources, and profile remain character-owned
state and are not stored in that projection.

The handle and actor-context boundaries currently guard local character profile
restore/capture, personal inventory use/checkpoint validation, trade
inventory/money/escrow and its delayed UI callbacks, local debug grants, selected
dialogue/cutscene/NPC callbacks, and the existing local resource/reward adapters.
Normal lobby teardown refunds trade escrow before the binding is invalidated; an
escrow that cannot be revalidated is quarantined instead of being silently
assigned to a different player or discarded. This is not yet durable transaction
recovery. Current joiner profiles also retain their legacy
host/world/save-hash location; stable campaign identity, revision lineage,
atomic character records, production-wide receipt routing, and the personal-grant
ledger are still required.

The stock graved-skull/Gerry compatibility bridge is intentionally narrower than
generic FlowScript authority. A client can initiate the validated stock terminal
action, but the host applies its explicit Gerry campaign/world repair helpers only
after consuming that actor's already committed terminal-operation evidence once.
A non-host accepts those helpers only from the current host. This protects that
existing adapter; it does not define authoritative scheduling, resumption, or
replay semantics for arbitrary scripts.

## Session startup

1. `CoopMod` loads configuration, applies Harmony patches, and creates the persistent managers.
2. The host creates a Steam lobby and selects a save.
3. Clients join and receive the host's lobby settings and save data.
4. The required roster loads the same base world.
5. `OnlineCoopManager` creates remote player representations on each peer.
6. `GameLoadSync` waits until the required roster is loaded and ready.
7. Gameplay synchronization is enabled.

The loading barrier prevents a required participant from entering gameplay while another required participant is still restoring the save or initializing world objects.

## Main components

| Component | Responsibility |
| --- | --- |
| `CoopMod` | Plugin entry point and persistent component setup. |
| `SteamLobbyManager` | Lobby creation, joining, metadata, and membership. |
| `SteamP2PManager` | Message transport, dispatch, reliability, and connection health. |
| `BinaryProtocol` | Message opcodes and binary reader/writer helpers. |
| `SaveTransferManager` | Transfers the host save to a joining client. |
| `GameLoadSync` | Coordinates loading and the ready barrier. |
| `OnlineCoopManager` | Remote player lifecycle, movement, following, and session updates. |
| `SyncBehaviour` | Shared lifecycle, sequence checking, and remote-apply protection for sync modules. |
| `ActorOperationContract` | Bounded actor-operation metadata, two-stage authority admission, and immutable execution context. |
| `ActorOperationSession` / `ActorOperationReceiptGate` | Host-owned application epoch plus bounded exact-replay, conflict, serialization, parent-evidence, and snapshot primitives for admitted mutations. |
| `CharacterActorContext` | Exact actor propagation for nested call stacks and delayed callbacks, with thread, admission, and stale-context checks. |
| `SteamIdCharacterHandle` / `SteamIdCharacterResolver` | Canonical Steam identity, authenticated lobby/admission binding, stale-continuation rejection, and exact-local live player resolution. |
| `WGORegistry` | Tracks world objects by stable identity. |
| `Patches/` | Captures game events and redirects behavior where required. |
| `UI/` | Multiplayer menus, lobby, server browser, chat, and controller navigation. |

## Synchronization model

The mod uses several forms of synchronization because not all state has the same requirements.

### Events

One-time actions are sent when they occur. Examples include dialogue advancement, quest changes, object spawning, object replacement, and cutscene camera changes.

### Periodic snapshots

State that may change through several game paths is compared and sent at an interval. Examples include crafting, technology, player parameters, quests, and zone state.

### Live updates

Movement and visual state are updated frequently. These messages favor responsiveness, while important lifecycle messages use reliable delivery.

### Host-authoritative requests

Some client actions cannot be safely applied independently on both peers. The client sends the intent to the host, the host performs or validates it, and the host sends the canonical result back.

```text
Client action
    │
    ▼
Request to host
    │
    ▼
Host applies shared mutation
    │
    ▼
Canonical result sent to client
```

## Preventing synchronization loops

Applying remote state often calls the same game methods that Harmony patches monitor. Without protection, receiving a message would immediately send it back.

Synchronization modules prevent this with:

- Remote-application guards.
- Per-sender sequence numbers.
- Short echo-suppression windows.
- Checks that distinguish the local player from the remote player proxy.
- Ownership checks for host-authoritative state.

New synchronization code should always define who owns the state and how remote application is prevented from becoming a new local event.

## World object identity

Graveyard Keeper represents most interactive entities as `WorldGameObject` instances. Network messages identify them primarily by `unique_id`.

When that is insufficient, resolution can also use:

- `custom_tag` for named story objects.
- `obj_id` for object type.
- Position as a fallback for otherwise identical objects.

`WGORegistry`, state baselines, spawn synchronization, replacement synchronization,
transform/activation messages, and destruction synchronization keep these
identities aligned between peers. Destruction is event-driven: state snapshots do
not infer removal from an absent object.

## Dialogue and cutscenes

Dialogue and cutscenes are shared live rather than replayed independently.

- Either participating player can advance dialogue.
- Speech bubbles are routed to the player who advanced the conversation.
- A nearby player can join a cutscene already in progress.
- The joining player is locked, walks toward the initiator, and follows scripted movement.
- Cutscene completion releases control on participating peers.
- Camera targets are mirrored for participating remote players.

Players outside the participation range can observe mirrored presentation while
continuing normal gameplay, but they cannot advance that cutscene's dialogue.

## Source layout

```text
src/
├── Bootstrap/       Plugin initialization and user-facing configuration
├── Features/        Save and standalone gameplay features
├── LocalCoop/       Experimental same-PC input, player, and camera runtime
├── Network/         Diagnostics, discovery, protocol, sessions, and Steam transport
├── Multiplayer/     Chat, gameplay, players, progression, sessions, and world state
├── Patches/         Core, local-co-op, save, UI, and online Harmony integration
├── UI/              Chat, customization, lobby, menus, players, and save screens
└── Utils/           Chat, dialogue, diagnostics, rendering, and Steam helpers
```

`Bootstrap/CoopMod.cs` is the plugin entry point and
`Bootstrap/ModConfig.cs` owns configuration. The network protocol belongs in
`Network/`; game-state ownership and serialization belong in `Multiplayer/`.
Harmony patches should stay small and forward captured changes to those modules.
