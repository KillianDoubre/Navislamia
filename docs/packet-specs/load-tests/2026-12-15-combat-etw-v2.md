# Test de charge Navislamia — 2026-12-15 12:14

- Étapes : 250, 500 clients, 120 s chacune après une montée de 20 client/s
- Comportement : marche toutes les ~3 s dans un rayon de 150, chat local toutes les ~15 s, combat contre les monstres à moins de 400 unités (20 s par cible)
- Charge : bots répartis sur les trois points de départ, groupes de 8 (création, invitations, chat de groupe toutes les ~15 s)
- Chasse : 25 terrains de monstres (805 monstres, niveau moyen 35), un groupe par terrain ; chaque bot devient immortel, niveau 60, et s'y téléporte (/immortal, /level, /warp)
- Profil CPU : 20 s échantillonnées au milieu de chaque étape (EventPipe, 1 échantillon par ms et par thread actif)
- Serveur observé : DevConsole (pid 16944), EventPipe actif
- Machine : 12 cœurs logiques ; les bots tournent sur la même machine que le serveur s'il est observé

Latences en millisecondes, mesurées par les bots entre l'envoi d'une requête et la réponse du serveur : p50 / p95 / p99 / max.

## 250 clients (136 s)

En jeu à la fin de l'étape : **249 / 250**.

| Mesure (client) | n | p50 / p95 / p99 / max |
|---|---:|---|
| Connexion auth (version → clé à usage unique) | 249 | 13,2 / 17,5 / 22,9 / 76,0 |
| Entrée en jeu (TM_CS_LOGIN → TS_SC_LOGIN_RESULT) | 249 | 4,0 / 6,4 / 9,8 / 29,8 |
| Écho de marche (TM_CS_MOVE_REQUEST → TS_SC_MOVE) | 5743 | 0,5 / 1,1 / 3,5 / 4682,5 |
| Écho de chat (TM_CS_CHAT_REQUEST → TS_SC_CHAT_LOCAL) | 2079 | 0,5 / 1,0 / 1,9 / 14,1 |
| Premier coup (TM_CS_ATTACK_REQUEST → TS_SC_ATTACK_EVENT) | 1207 | 93,7 / 17249,9 / 19951,1 / 20132,5 |
| Écho du chat de groupe (TM_CS_CHAT_REQUEST type 10 → TS_SC_CHAT) | 2048 | 0,5 / 1,1 / 2,1 / 6,2 |

Trafic : 3069 trames/s et 179,0 Kio/s reçues par l'ensemble des bots, 119 trames/s envoyées. Marches 5762 (sans écho en 5 s : 2), chats 2079, attaques 1221, coups portés 9135, monstres tués 143, morts 0, entrées dans un groupe 217, chats de groupe 2048.

Serveur :

- CPU 2 % en moyenne, 13 % au plus (part de la machine) ; mémoire 902 Mo au plus ; 39 threads au plus
- Pool de threads : 24 threads au plus, file d'attente 30 au plus
- GC : 0,1 % du temps, 1 collectes de génération 2, allocation 11,5 Mio/s ; exceptions 1
- Verrous : 2161 attentes, 1,8 ms d'attente par seconde (242 ms au total)

| Boucle | ticks | p50 typique | p95 / p99 de la pire seconde | intervalle |
|---|---:|---:|---|---:|
| monster-ai | 450 | 2,07 | 19,3 / 19,3 | 300 |
| combat | 1350 | 0,46 | 10,5 / 10,5 | 100 |
| casts | 2700 | 0,21 | 4,4 / 4,4 | 50 |
| monster-movement | 270 | 0,96 | 4,2 / 4,2 | 500 |
| regeneration | 45 | 0,40 | 3,8 / 3,8 | 3000 |
| buffs | 270 | 0,24 | 3,2 / 3,2 | 500 |
| pets | 540 | 0,15 | 2,8 / 2,8 | 250 |
| creatures | 1350 | 0,01 | 0,7 / 0,7 | 100 |
| ground-items | 135 | 0,00 | 0,3 / 0,3 | 1000 |
| skill-effects | 2700 | 0,00 | 0,0 / 0,0 | 50 |

| Mesure (serveur, ms) | n | p50 typique | p95 / p99 de la pire seconde |
|---|---:|---:|---|
| Délai d'envoi (file → socket) | 302191 | 0,13 | 3,1 / 7,6 |
| Visibilité des objets (PNJ, monstres, props, objets) | 5710 | 0,05 | 3,0 / 4,4 |
| Visibilité entre joueurs (diffusion d'une marche) | 5710 | 0,03 | 0,4 / 4,2 |

Traitement synchrone des trames reçues, les dix plus lentes :

| Trame | n | p50 typique | p95 / p99 de la pire seconde (ms) |
|---|---:|---:|---|
| 20 | 5468 | 0,042 | 10,61 / 34,25 |
| 5 | 5726 | 0,133 | 3,08 / 4,49 |
| 2001 | 249 | 0,517 | 4,17 / 4,17 |
| 1 | 249 | 0,444 | 2,70 / 2,70 |
| 150 | 627 | 0,054 | 0,84 / 0,84 |
| 100 | 1217 | 0,011 | 0,32 / 0,32 |
| 2 | 996 | 0,005 | 0,02 / 0,22 |
| 2005 | 249 | 0,030 | 0,08 / 0,08 |
| 50 | 249 | 0,013 | 0,03 / 0,03 |

Écritures sur les sockets : 2224 par seconde, 1 trame(s) par écriture en médiane (p95 15 dans la pire seconde).
Le serveur a écrit 177,6 Kio/s sur ses sockets ; 111 trames de jeu reçues par seconde.

Problèmes relevés par les bots :

- refus : requête 5 → code 6 : 157
- connexion : délai dépassé (no frame 10000 within 30 s) : 1

### Profil CPU du serveur (20 s échantillonnées, ETW)

Profil **complet (ETW)** : 3573 échantillons du noyau pour le processus du serveur — noyau, runtime natif (GC, JIT, verrous) et code managé —, soit ≈ 179 ms de CPU par seconde (≈ 17,9 % d'un cœur) ; 80,9 % passent par le code du serveur. Trace : `250-clients.etl` (PerfView, Visual Studio), piles repliées : `250-clients.folded` (https://www.speedscope.app ou flamegraph.pl).

**Temps par module** (module de la feuille de chaque pile) : ntoskrnl 28,5 % · tcpip.sys 13,5 % · netio.sys 11,8 % · coreclr 11,3 % · System.Private.CoreLib 9,3 % · Modules.Game 9,2 % · afd.sys 2,9 % · ? 2,1 % · ntdll 2,0 % · ndis.sys 1,3 %.

**Lignes chaudes** : la première ligne du code du serveur sur chaque pile, avec ce qu'elle appelle.

| Ligne | Méthode | part | ms/s | appels où le temps passe |
|---|---|---:|---:|---|
| `Game/Network/Connection.cs:399` | Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 52,9 % | 95 | RtlLookupEntryHashTable 1,8 % ; KxWaitForLockOwnerShip 1,7 % ; KeAcquireInStackQueuedSpinLock 1,2 % |
| `Game/Services/QuestService.cs:518` | Navislamia.Game.Services.QuestService+<>c__DisplayClass41_0+<<OnMonsterKilledAsync>b__0>d.MoveNext | 1,4 % | 2 | dynamicClass.ResolveService 0,1 % ; System.RuntimeType.get_IsConstructedGenericType 0,1 % ; JIT_TrialAllocSFastMP_InlineGetThread 0,1 % |
| `Game/Services/QuestService.cs:545` | Navislamia.Game.Services.QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext | 1,1 % | 2 | JIT_CheckedWriteBarrier 0,1 % ; System.Runtime.CompilerServices.CastHelpers.ChkCastClassSpecial 0,1 % ; Microsoft.EntityFrameworkCore.Storage.RelationalTypeMappingSource.FindMapping 0,1 % |
| `Game/Network/Connection.cs:356` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,7 % | 1 | System.Diagnostics.Metrics.AggregationManager+<>c.<.ctor>b__31_0 0,2 % ; System.Diagnostics.Metrics.ExponentialHistogramAggregator.Update 0,1 % ; ObjHeader::EnterObjMonitorHelperSpin 0,1 % |
| `Game/Services/SkillCastService.Periodic.cs:44` | Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 0,7 % | 1 | KiAcquirePrcbLocksForIsolationUnit 0,0 % ; nvlddmkm.sys!0xfffff8056292b7dd 0,0 % |
| `Game/Network/Connection.cs:355` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,7 % | 1 | JIT_MonReliableEnter_Portable 0,1 % ; System.Diagnostics.Metrics.ExponentialHistogramAggregator.Update 0,1 % ; System.Diagnostics.Metrics.AggregationManager+<>c.<.ctor>b__31_3 0,1 % |
| `Game/Network/Clients/GameClient.cs:1486` | Navislamia.Game.Network.Clients.GameClient.HandleChatRequest | 0,7 % | 1 | System.Runtime.CompilerServices.CastHelpers.StelemRef 0,2 % ; WKS::gc_heap::find_first_object 0,1 % ; ??AwareLock::EnterEpilogHelper 0,1 % |
| `Game/Network/Connection.cs:444` | Navislamia.Game.Network.Connection.Listen | 0,7 % | 1 | MiProbeLockFrame 0,1 % ; AfdBReceive 0,1 % ; KxWaitForSpinLockAndAcquire 0,1 % |
| `Game/Network/Connection.cs:354` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,6 % | 1 | System.Diagnostics.Metrics.AggregationManager+<>c.<.ctor>b__31_2 0,2 % ; System.Diagnostics.Metrics.CounterAggregator.Update 0,1 % ; JIT_MonReliableEnter_Portable 0,1 % |
| `Game/Services/MonsterAiService.cs:412` | Navislamia.Game.Services.MonsterAiService.ToOtherWatchers | 0,5 % | 1 | JIT_MonEnter_Portable 0,2 % ; System.Collections.Concurrent.ConcurrentDictionary`2[System.__Canon,System.__Canon].GetValues 0,1 % ; System.Runtime.CompilerServices.CastHelpers.StelemRef 0,1 % |
| `Game/Services/SkillCastService.Periodic.cs:46` | Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 0,4 % | 1 | memset 0,0 % ; KzReleaseAdditionalPrcbLocks 0,0 % |
| `Game/Network/Connection.cs:317` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,4 % | 1 | System.Threading.CancellationTokenSource.Register 0,2 % ; System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelReader[Navislamia.Game.Network.Connection+Outgoing].WaitToReadAsync 0,1 % ; JIT_MonReliableEnter_Portable 0,0 % |
| `Game/Network/Connection.cs:381` | Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 0,4 % | 1 | JIT_GetSharedGCThreadStaticBaseDynamicClass 0,3 % ; System.Buffers.SharedArrayPool`1[System.Byte].Rent 0,1 % ; usbhub3.sys!0xfffff80562786ccd 0,0 % |
| `Game/Network/Clients/ConnectionInfo.cs:614` | Navislamia.Game.Network.Clients.ConnectionInfo.GetMonsterHandle | 0,4 % | 1 | System.Collections.Generic.Dictionary`2[System.Int64,System.UInt32].FindValue 0,4 % |
| `Game/Services/MonsterAiService.cs:115` | Navislamia.Game.Services.MonsterAiService.Acquire | 0,4 % | 1 | System.Collections.Generic.List`1[System.Int64].AddRange 0,2 % ; System.Runtime.CompilerServices.CastHelpers.IsInstanceOfInterface 0,1 % |
| `Game/Services/MonsterWorldState.cs:530` | Navislamia.Game.Services.MonsterWorldState.TryGetInstance | 0,4 % | 1 | System.Collections.Generic.Dictionary`2[System.Int64,Navislamia.Game.Services.MonsterInstance].TryGetValue 0,3 % ; KiStartRescheduleContext 0,0 % |
| `Game/Services/ObserverFrames.cs:33` | Navislamia.Game.Services.ObserverFrames.SendMonsterFrame | 0,3 % | 1 | System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelWriter[Navislamia.Game.Network.Connection+Outgoing].TryWrite 0,1 % ; JIT_ByRefWriteBarrier 0,0 % |
| `Game/Network/Connection.cs:328` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,3 % | 1 | System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelReader[Navislamia.Game.Network.Connection+Outgoing].TryRead 0,1 % ; System.Collections.Concurrent.SingleProducerSingleConsumerQueue`1[Navislamia.Game.Network.Connection+Outgoing].TryDequeue 0,1 % |
| `Game/Maps/Collision/CollisionMap.cs:177` | Navislamia.Game.Maps.Collision.CollisionMap.IsWalkBlocked | 0,3 % | 1 | KiSearchForNewThreadsForRescheduleContext 0,0 % |
| `Game/Network/Clients/GameClient.cs:2790` | Navislamia.Game.Network.Clients.GameClient.OnDataReceived | 0,3 % | 1 | JIT_MonReliableEnter_Portable 0,1 % ; System.Diagnostics.Metrics.ExponentialHistogramAggregator.Update 0,0 % ; System.Collections.Concurrent.ConcurrentDictionary`2[System.Diagnostics.Metrics.ObjectSequence1,System.__Canon].TryGetValue 0,0 % |
| `Game/Maps/Collision/CollisionMap.cs:140` | Navislamia.Game.Maps.Collision.CollisionMap.IsBlocked | 0,3 % | 1 | System.Collections.Generic.Dictionary`2[System.Int64,System.__Canon].FindValue 0,3 % |
| `Game/Services/SkillCastService.cs:396` | Navislamia.Game.Services.SkillCastService.ProcessCasts | 0,3 % | 1 | JIT_MonReliableEnter_Portable 0,3 % |
| `Game/Network/Connection.cs:413` | Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 0,3 % | 1 | JIT_GetSharedGCThreadStaticBaseDynamicClass 0,1 % |
| `Game/Network/Clients/GameClient.cs:1492` | Navislamia.Game.Network.Clients.GameClient.HandleChatRequest | 0,3 % | 0 |  |
| `Game/Services/SkillCastService.Periodic.cs:48` | Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 0,3 % | 0 |  |

**Chemins chauds** : les appels du code du serveur, de la racine à la feuille.

| Chemin | part | ms/s |
|---|---:|---:|
| Connection+<SendLoop>d__50.MoveNext → Connection.SendBatchAsync → Connection+<SendBatchAsync>d__51.MoveNext | 54,1 % | 97 |
| Connection+<SendLoop>d__50.MoveNext | 4,4 % | 8 |
| SkillCastService+<RunCastsAsync>d__94.MoveNext → SkillCastService.ProcessPeriodicStates | 1,5 % | 3 |
| QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext → CharacterGate+<RunAsync>d__3.MoveNext → QuestService+<RefreshAsync>d__42.MoveNext → QuestService+<OnMonsterKilledAsync>d__41.MoveNext → CharacterGate.RunAsync → CharacterGate+<RunAsync>d__3.MoveNext → QuestService+<>c__DisplayClass41_0.<OnMonsterKilledAsync>b__0 → QuestService+<>c__DisplayClass41_0+<<OnMonsterKilledAsync>b__0>d.MoveNext | 1,5 % | 3 |
| CombatService+<RunAsync>d__38.MoveNext → CombatService.Tick → CombatService.ProcessSwing → CombatService.ApplyDamage → QuestService+<OnMonsterKilledAsync>d__41.MoveNext → QuestService.RefreshAsync → QuestService+<RefreshAsync>d__42.MoveNext → CharacterGate+<RunAsync>d__3.MoveNext → QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext | 1,3 % | 2 |
| Connection.OnReceive → GameClient.OnDataReceived → GameClient.ReceiveFrames → GameClient.HandleChatRequest | 1,2 % | 2 |
| Connection.OnReceive → Connection.Listen | 0,7 % | 1 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Acquire | 0,6 % | 1 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Act → MonsterAiService.Attack → MonsterAiService.ToOtherWatchers | 0,6 % | 1 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Acquire → MonsterWorldState.CollectAcquireCandidates → MonsterWorldState.TryGetInstance | 0,4 % | 1 |
| SkillCastService+<RunCastsAsync>d__94.MoveNext → SkillCastService.ProcessPeriodicStates → SkillCastService.EnergyRetention | 0,4 % | 1 |
| CombatService+<RunAsync>d__38.MoveNext → CombatService.Tick → CombatService.ProcessSwing → ObserverFrames.SendMonsterFrame | 0,4 % | 1 |
| Connection.OnReceive → GameClient.OnDataReceived → GameClient.ReceiveFrames → GameClient.HandleMoveRequest → PlayerVisibilityService.OnMove → PlayerVisibilityService.SyncCore | 0,4 % | 1 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Acquire → MonsterWorldState.CollectAcquireCandidates | 0,3 % | 1 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Act → MonsterAiService.Chase → MonsterAiService.ChaseTo → MonsterAiService.ToOtherWatchers | 0,3 % | 1 |

<details><summary>Méthodes du serveur, temps inclusif, et méthodes les plus coûteuses en temps propre</summary>

| Méthode (inclusif) | part |
|---|---:|
| Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 59,0 % |
| Navislamia.Game.Network.Connection.SendBatchAsync | 54,6 % |
| Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 54,4 % |
| Navislamia.Game.Network.Connection.OnReceive | 5,9 % |
| Navislamia.Game.Network.Clients.GameClient.OnDataReceived | 5,1 % |
| Navislamia.Game.Network.Clients.GameClient.ReceiveFrames | 4,8 % |
| Navislamia.Game.Services.CombatService.Tick | 4,5 % |
| Navislamia.Game.Services.CombatService+<RunAsync>d__38.MoveNext | 4,5 % |
| Navislamia.Game.Services.CombatService.ProcessSwing | 4,4 % |
| Navislamia.Game.Services.MonsterAiService+<RunAsync>d__11.MoveNext | 4,3 % |
| Navislamia.Game.Services.CharacterGate+<RunAsync>d__3.MoveNext | 2,9 % |
| Navislamia.Game.Network.Clients.GameClient.HandleMoveRequest | 2,9 % |
| Navislamia.Game.Services.QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext | 2,8 % |
| Navislamia.Game.Services.SkillCastService+<RunCastsAsync>d__94.MoveNext | 2,7 % |
| Navislamia.Game.Services.QuestService+<RefreshAsync>d__42.MoveNext | 2,7 % |
| Navislamia.Game.Services.QuestService+<OnMonsterKilledAsync>d__41.MoveNext | 2,7 % |
| Navislamia.Game.Services.MonsterAiService.Act | 2,7 % |
| Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 2,3 % |
| Navislamia.Game.Services.CombatService.ApplyDamage | 2,0 % |
| Navislamia.Game.Services.QuestService+<>c__DisplayClass41_0+<<OnMonsterKilledAsync>b__0>d.MoveNext | 1,7 % |
| Navislamia.Game.Network.Clients.GameClient.SyncVisibleObjects | 1,6 % |
| Navislamia.Game.Services.QuestService+<>c__DisplayClass41_0.<OnMonsterKilledAsync>b__0 | 1,6 % |
| Navislamia.Game.Services.MonsterAiService.Acquire | 1,5 % |
| Navislamia.Game.Network.Clients.GameClient.HandleChatRequest | 1,5 % |
| Navislamia.Game.Services.CharacterGate.RunAsync | 1,5 % |

| Méthode (temps propre, tout module) | part |
|---|---:|
| ThreadNative::SpinWait | 3,6 % |
| RtlLookupEntryHashTable | 1,8 % |
| KxWaitForLockOwnerShip | 1,8 % |
| JIT_MonReliableEnter_Portable | 1,3 % |
| Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 1,3 % |
| KeAcquireInStackQueuedSpinLock | 1,2 % |
| MiFillSystemPtes | 1,2 % |
| TcpTcbReceive | 1,2 % |
| Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 1,0 % |
| WfpFindAndRefFlowContext | 1,0 % |
| Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 1,0 % |
| FindMatchingEntries | 1,0 % |
| SwapContext | 0,9 % |
| IsMatchingEntryHelper | 0,8 % |
| AfdTLCompleteBufferUserReceive | 0,8 % |
| KzRaiseIrql | 0,8 % |
| TcpDequeueTcbSend | 0,8 % |
| System.Collections.Generic.Dictionary`2[System.Int64,System.UInt32].FindValue | 0,7 % |
| ObpReferenceObjectByHandleWithTag | 0,7 % |
| StreamGetCalloutAndDataContexts | 0,7 % |
| __memset_spec_plain | 0,6 % |
| KiSystemServiceUser | 0,6 % |
| NtDelayExecution | 0,6 % |
| KeYieldExecution | 0,6 % |
| System.Runtime.CompilerServices.CastHelpers.IsInstanceOfClass | 0,6 % |

</details>

## 500 clients (136 s)

En jeu à la fin de l'étape : **499 / 500**.

| Mesure (client) | n | p50 / p95 / p99 / max |
|---|---:|---|
| Connexion auth (version → clé à usage unique) | 250 | 13,2 / 15,5 / 18,3 / 19,4 |
| Entrée en jeu (TM_CS_LOGIN → TS_SC_LOGIN_RESULT) | 250 | 4,1 / 6,3 / 8,0 / 8,6 |
| Écho de marche (TM_CS_MOVE_REQUEST → TS_SC_MOVE) | 12543 | 1,3 / 2,7 / 6,4 / 3450,9 |
| Écho de chat (TM_CS_CHAT_REQUEST → TS_SC_CHAT_LOCAL) | 4332 | 1,2 / 2,7 / 6,2 / 77,3 |
| Premier coup (TM_CS_ATTACK_REQUEST → TS_SC_ATTACK_EVENT) | 2449 | 88,2 / 18879,7 / 20123,4 / 20166,7 |
| Écho du chat de groupe (TM_CS_CHAT_REQUEST type 10 → TS_SC_CHAT) | 4290 | 1,2 / 2,7 / 6,2 / 77,2 |

Trafic : 8437 trames/s et 454,1 Kio/s reçues par l'ensemble des bots, 213 trames/s envoyées. Marches 12554 (sans écho en 5 s : 2), chats 4332, attaques 2485, coups portés 16461, monstres tués 279, morts 0, entrées dans un groupe 219, chats de groupe 4290.

Serveur :

- CPU 3 % en moyenne, 20 % au plus (part de la machine) ; mémoire 1137 Mo au plus ; 38 threads au plus
- Pool de threads : 19 threads au plus, file d'attente 149 au plus
- GC : 0,5 % du temps, 3 collectes de génération 2, allocation 19,0 Mio/s ; exceptions 0
- Verrous : 5679 attentes, 7,0 ms d'attente par seconde (958 ms au total)

| Boucle | ticks | p50 typique | p95 / p99 de la pire seconde | intervalle |
|---|---:|---:|---|---:|
| monster-ai | 454 | 4,11 | 191,0 / 191,0 | 300 |
| combat | 1360 | 1,01 | 111,8 / 111,8 | 100 |
| casts | 2717 | 0,36 | 7,1 / 7,1 | 50 |
| monster-movement | 272 | 1,38 | 6,0 / 6,0 | 500 |
| pets | 544 | 0,25 | 5,5 / 5,5 | 250 |
| buffs | 272 | 0,45 | 3,7 / 3,7 | 500 |
| creatures | 1360 | 0,01 | 3,4 / 3,4 | 100 |
| regeneration | 46 | 0,67 | 2,8 / 2,8 | 3000 |
| ground-items | 136 | 0,01 | 1,2 / 1,2 | 1000 |
| skill-effects | 2717 | 0,00 | 0,0 / 0,0 | 50 |

| Mesure (serveur, ms) | n | p50 typique | p95 / p99 de la pire seconde |
|---|---:|---:|---|
| Délai d'envoi (file → socket) | 814700 | 0,29 | 5,6 / 11,6 |
| Visibilité des objets (PNJ, monstres, props, objets) | 12470 | 0,06 | 6,4 / 17,0 |
| Visibilité entre joueurs (diffusion d'une marche) | 12470 | 0,04 | 0,7 / 16,9 |

Traitement synchrone des trames reçues, les dix plus lentes :

| Trame | n | p50 typique | p95 / p99 de la pire seconde (ms) |
|---|---:|---:|---|
| 5 | 12484 | 0,144 | 6,50 / 17,19 |
| 2001 | 250 | 0,520 | 6,73 / 6,73 |
| 20 | 9941 | 0,052 | 1,44 / 6,34 |
| 150 | 1004 | 0,075 | 4,98 / 4,98 |
| 100 | 2477 | 0,010 | 4,20 / 4,20 |
| 1 | 250 | 0,458 | 1,08 / 1,08 |
| 2005 | 250 | 0,031 | 0,09 / 0,09 |
| 2 | 1000 | 0,005 | 0,01 / 0,05 |
| 50 | 250 | 0,013 | 0,03 / 0,03 |

Écritures sur les sockets : 5992 par seconde, 1 trame(s) par écriture en médiane (p95 4 dans la pire seconde).
Le serveur a écrit 451,5 Kio/s sur ses sockets ; 205 trames de jeu reçues par seconde.

Problèmes relevés par les bots :

- refus : requête 5 → code 6 : 396

### Profil CPU du serveur (20 s échantillonnées, ETW)

Profil **complet (ETW)** : 7282 échantillons du noyau pour le processus du serveur — noyau, runtime natif (GC, JIT, verrous) et code managé —, soit ≈ 364 ms de CPU par seconde (≈ 36,4 % d'un cœur) ; 88,8 % passent par le code du serveur. Trace : `500-clients.etl` (PerfView, Visual Studio), piles repliées : `500-clients.folded` (https://www.speedscope.app ou flamegraph.pl).

**Temps par module** (module de la feuille de chaque pile) : ntoskrnl 28,4 % · netio.sys 14,5 % · tcpip.sys 13,8 % · coreclr 9,6 % · Modules.Game 9,4 % · System.Private.CoreLib 8,2 % · afd.sys 2,6 % · ndis.sys 2,3 % · System.Threading.Channels 1,6 % · ntdll 1,6 %.

**Lignes chaudes** : la première ligne du code du serveur sur chaque pile, avec ce qu'elle appelle.

| Ligne | Méthode | part | ms/s | appels où le temps passe |
|---|---|---:|---:|---|
| `Game/Network/Connection.cs:399` | Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 60,6 % | 221 | KxWaitForLockOwnerShip 2,7 % ; RtlLookupEntryHashTable 2,0 % ; MiFillSystemPtes 1,6 % |
| `Game/Services/QuestService.cs:518` | Navislamia.Game.Services.QuestService+<>c__DisplayClass41_0+<<OnMonsterKilledAsync>b__0>d.MoveNext | 1,4 % | 5 | JIT_TrialAllocSFastMP_InlineGetThread 0,1 % ; System.Collections.Generic.Dictionary`2[Microsoft.Extensions.DependencyInjection.ServiceLookup.ServiceCacheKey,System.__Canon].FindValue 0,1 % ; WKS::gc_heap::find_first_object 0,1 % |
| `Game/Services/QuestService.cs:545` | Navislamia.Game.Services.QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext | 1,2 % | 4 | WKS::gc_heap::find_first_object 0,0 % ; JIT_InitPInvokeFrame 0,0 % ; System.Runtime.CompilerServices.CastHelpers.IsInstanceOfClass 0,0 % |
| `Game/Maps/Collision/CollisionMap.cs:43` | Navislamia.Game.Maps.Collision.BlockPolygon.Contains | 0,9 % | 3 |  |
| `Game/Network/Connection.cs:444` | Navislamia.Game.Network.Connection.Listen | 0,7 % | 2 | WSARecv 0,1 % ; MiSetProbePagesAhead 0,1 % ; TcpQueryMicrosecondCount 0,1 % |
| `Game/Network/Connection.cs:354` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,7 % | 2 | System.Diagnostics.Metrics.AggregationManager+<>c.<.ctor>b__31_2 0,2 % ; JIT_MonReliableEnter_Portable 0,1 % ; System.Diagnostics.Metrics.CounterAggregator.Update 0,0 % |
| `Game/Network/Connection.cs:355` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,6 % | 2 | System.Diagnostics.Metrics.AggregationManager+<>c.<.ctor>b__31_3 0,2 % ; ObjHeader::EnterObjMonitorHelperSpin 0,1 % ; JIT_MonReliableEnter_Portable 0,1 % |
| `Game/Network/Clients/GameClient.cs:1486` | Navislamia.Game.Network.Clients.GameClient.HandleChatRequest | 0,6 % | 2 | System.Runtime.CompilerServices.CastHelpers.StelemRef 0,2 % ; System.Collections.Concurrent.ConcurrentDictionary`2[System.UInt32,System.__Canon].GetValues 0,1 % ; ObjHeader::EnterObjMonitorHelperSpin 0,0 % |
| `Game/Services/SkillCastService.Periodic.cs:44` | Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 0,6 % | 2 | KiUpdateThreadQosGroupingSummaries 0,0 % |
| `Game/Network/Connection.cs:317` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,5 % | 2 | System.Threading.CancellationTokenSource.Register 0,1 % ; System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelReader[Navislamia.Game.Network.Connection+Outgoing].WaitToReadAsync 0,1 % ; JIT_MonReliableEnter_Portable 0,1 % |
| `Game/Network/Connection.cs:344` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,5 % | 2 | System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelReader[Navislamia.Game.Network.Connection+Outgoing].TryRead 0,2 % ; System.Collections.Concurrent.SingleProducerSingleConsumerQueue`1[Navislamia.Game.Network.Connection+Outgoing].TryDequeue 0,0 % ; KeRemoveQueueEx 0,0 % |
| `Game/Network/Connection.cs:356` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,5 % | 2 | RtlQueryPerformanceCounter 0,1 % ; System.Diagnostics.Metrics.ExponentialHistogramAggregator.Update 0,1 % ; System.Diagnostics.Stopwatch.GetElapsedTime 0,0 % |
| `Game/Services/ObserverFrames.cs:33` | Navislamia.Game.Services.ObserverFrames.SendMonsterFrame | 0,5 % | 2 | System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelWriter[Navislamia.Game.Network.Connection+Outgoing].TryWrite 0,2 % ; System.Threading.Channels.AsyncOperation`1[System.Boolean].SignalCompletion 0,0 % ; JIT_MonReliableEnter_Portable 0,0 % |
| `Game/Network/Clients/ConnectionInfo.cs:614` | Navislamia.Game.Network.Clients.ConnectionInfo.GetMonsterHandle | 0,4 % | 2 | System.Collections.Generic.Dictionary`2[System.Int64,System.UInt32].FindValue 0,4 % |
| `Game/Maps/Collision/CollisionMap.cs:140` | Navislamia.Game.Maps.Collision.CollisionMap.IsBlocked | 0,4 % | 2 | System.Collections.Generic.Dictionary`2[System.Int64,System.__Canon].FindValue 0,4 % ; KiSearchForNewThreadsForRescheduleContext 0,0 % |
| `Game/Network/Connection.cs:328` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,4 % | 2 | System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelReader[Navislamia.Game.Network.Connection+Outgoing].TryRead 0,2 % ; JIT_ByRefWriteBarrier 0,1 % ; System.Collections.Concurrent.SingleProducerSingleConsumerQueue`1[Navislamia.Game.Network.Connection+Outgoing].TryDequeue 0,1 % |
| `Game/Services/PlayerVisibilityService.cs:450` | Navislamia.Game.Services.PlayerVisibilityService.Send | 0,4 % | 1 | System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelWriter[Navislamia.Game.Network.Connection+Outgoing].TryWrite 0,1 % ; RtlQueryPerformanceCounter 0,0 % ; JIT_MonReliableEnter_Portable 0,0 % |
| `Game/Network/Clients/ConnectionInfo.cs:612` | Navislamia.Game.Network.Clients.ConnectionInfo.GetMonsterHandle | 0,3 % | 1 | JIT_MonReliableEnter_Portable 0,3 % ; KiSearchForNewThreadsForRescheduleContext 0,0 % |
| `Game/Services/SkillCastService.Periodic.cs:46` | Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 0,3 % | 1 | WKS::gc_heap::mark_through_cards_for_segments 0,0 % ; JIT_TrialAllocSFastMP_InlineGetThread 0,0 % ; WKS::gc_heap::find_first_object 0,0 % |
| `Game/Services/SkillCastService.Periodic.cs:57` | Navislamia.Game.Services.SkillCastService.EnergyRetention | 0,3 % | 1 | JIT_MonReliableEnter_Portable 0,2 % ; KiCaptureTotalCyclesCurrentThread 0,0 % |
| `Game/Network/Connection.cs:324` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,3 % | 1 | System.Array.Clear 0,2 % ; System.SpanHelpers.ClearWithReferences 0,0 % ; KiCallInterruptServiceRoutine 0,0 % |
| `Game/Services/SkillCastService.cs:396` | Navislamia.Game.Services.SkillCastService.ProcessCasts | 0,3 % | 1 | JIT_MonReliableEnter_Portable 0,2 % |
| `Game/Services/PlayerVisibilityService.cs:330` | Navislamia.Game.Services.PlayerVisibilityService.Observers | 0,3 % | 1 | JIT_MonReliableEnter_Portable 0,1 % |
| `Game/Services/MonsterWorldState.cs:530` | Navislamia.Game.Services.MonsterWorldState.TryGetInstance | 0,3 % | 1 | System.Collections.Generic.Dictionary`2[System.Int64,Navislamia.Game.Services.MonsterInstance].TryGetValue 0,2 % |
| `Connection+<SendLoop>d__50.MoveNext +IL_0131` | Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 0,3 % | 1 | System.Runtime.CompilerServices.YieldAwaitable+YieldAwaiter.System.Runtime.CompilerServices.IStateMachineBoxAwareAwaiter.AwaitUnsafeOnCompleted 0,2 % ; System.Runtime.CompilerServices.AsyncTaskMethodBuilder`1[System.Threading.Tasks.VoidTaskResult].AwaitUnsafeOnCompleted 0,0 % ; KiSearchForNewThreadsForRescheduleContext 0,0 % |

**Chemins chauds** : les appels du code du serveur, de la racine à la feuille.

| Chemin | part | ms/s |
|---|---:|---:|
| Connection+<SendLoop>d__50.MoveNext → Connection.SendBatchAsync → Connection+<SendBatchAsync>d__51.MoveNext | 61,6 % | 224 |
| Connection+<SendLoop>d__50.MoveNext | 5,0 % | 18 |
| QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext → CharacterGate+<RunAsync>d__3.MoveNext → QuestService+<RefreshAsync>d__42.MoveNext → QuestService+<OnMonsterKilledAsync>d__41.MoveNext → CharacterGate.RunAsync → CharacterGate+<RunAsync>d__3.MoveNext → QuestService+<>c__DisplayClass41_0.<OnMonsterKilledAsync>b__0 → QuestService+<>c__DisplayClass41_0+<<OnMonsterKilledAsync>b__0>d.MoveNext | 1,4 % | 5 |
| SkillCastService+<RunCastsAsync>d__94.MoveNext → SkillCastService.ProcessPeriodicStates | 1,3 % | 5 |
| CombatService+<RunAsync>d__38.MoveNext → CombatService.Tick → CombatService.ProcessSwing → CombatService.ApplyDamage → QuestService+<OnMonsterKilledAsync>d__41.MoveNext → QuestService.RefreshAsync → QuestService+<RefreshAsync>d__42.MoveNext → CharacterGate+<RunAsync>d__3.MoveNext → QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext | 1,2 % | 4 |
| Connection.OnReceive → GameClient.OnDataReceived → GameClient.ReceiveFrames → GameClient.HandleChatRequest | 1,1 % | 4 |
| Connection+<SendLoop>d__50.MoveNext → Connection.SendBatchAsync → Connection+<SendBatchAsync>d__51.MoveNext → Rc4Cipher.Code | 0,8 % | 3 |
| Connection.OnReceive → Connection.Listen | 0,7 % | 2 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Act → MonsterAiService.Chase → MonsterAiService.ChaseTo → MonsterWorldState.BeginWalk → PathFinder.Find → BlockPolygon.Contains | 0,5 % | 2 |
| Connection.OnReceive → GameClient.OnDataReceived → GameClient.ReceiveFrames → GameClient.HandleMoveRequest → PlayerVisibilityService.OnMove → PlayerVisibilityService.SyncCore | 0,5 % | 2 |
| CombatService+<RunAsync>d__38.MoveNext → CombatService.Tick → CombatService.ProcessSwing → ObserverFrames.SendMonsterFrame | 0,5 % | 2 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Act → MonsterAiService.Chase → MonsterAiService.ChaseTo → MonsterWorldState.BeginWalk → PathFinder.Find → PathFinder.InsideAny → BlockPolygon.Contains | 0,5 % | 2 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Act → MonsterAiService.Attack → MonsterAiService.ToOtherWatchers | 0,5 % | 2 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Acquire | 0,5 % | 2 |
| MonsterAiService+<RunAsync>d__11.MoveNext → MonsterAiService.Act → MonsterAiService.Attack → MonsterAiService.ToOtherWatchers → ConnectionInfo.GetMonsterHandle | 0,4 % | 2 |

<details><summary>Méthodes du serveur, temps inclusif, et méthodes les plus coûteuses en temps propre</summary>

| Méthode (inclusif) | part |
|---|---:|
| Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 67,6 % |
| Navislamia.Game.Network.Connection.SendBatchAsync | 62,6 % |
| Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 62,4 % |
| Navislamia.Game.Network.Connection.OnReceive | 6,4 % |
| Navislamia.Game.Network.Clients.GameClient.OnDataReceived | 5,8 % |
| Navislamia.Game.Network.Clients.GameClient.ReceiveFrames | 5,7 % |
| Navislamia.Game.Services.CombatService+<RunAsync>d__38.MoveNext | 4,4 % |
| Navislamia.Game.Services.CombatService.Tick | 4,4 % |
| Navislamia.Game.Services.CombatService.ProcessSwing | 4,2 % |
| Navislamia.Game.Services.MonsterAiService+<RunAsync>d__11.MoveNext | 4,2 % |
| Navislamia.Game.Network.Clients.GameClient.HandleMoveRequest | 3,9 % |
| Navislamia.Game.Services.MonsterAiService.Act | 3,1 % |
| Navislamia.Game.Services.CharacterGate+<RunAsync>d__3.MoveNext | 2,9 % |
| Navislamia.Game.Services.QuestService+<>c__DisplayClass42_0+<<RefreshAsync>b__0>d.MoveNext | 2,7 % |
| Navislamia.Game.Services.QuestService+<RefreshAsync>d__42.MoveNext | 2,6 % |
| Navislamia.Game.Services.QuestService+<OnMonsterKilledAsync>d__41.MoveNext | 2,6 % |
| Navislamia.Game.Services.SkillCastService+<RunCastsAsync>d__94.MoveNext | 2,4 % |
| Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 2,2 % |
| Navislamia.Game.Network.Clients.GameClient.SyncVisibleObjects | 2,0 % |
| Navislamia.Game.Services.CombatService.ApplyDamage | 1,8 % |
| Navislamia.Game.Services.QuestService+<>c__DisplayClass41_0+<<OnMonsterKilledAsync>b__0>d.MoveNext | 1,6 % |
| Navislamia.Game.Services.MonsterAiService.ChaseTo | 1,6 % |
| Navislamia.Game.Services.MonsterAiService.Chase | 1,6 % |
| Navislamia.Game.Services.QuestService+<>c__DisplayClass41_0.<OnMonsterKilledAsync>b__0 | 1,6 % |
| Navislamia.Game.Services.CharacterGate.RunAsync | 1,4 % |

| Méthode (temps propre, tout module) | part |
|---|---:|
| KxWaitForLockOwnerShip | 2,7 % |
| RtlLookupEntryHashTable | 2,0 % |
| JIT_MonReliableEnter_Portable | 1,8 % |
| ThreadNative::SpinWait | 1,7 % |
| MiFillSystemPtes | 1,6 % |
| TcpTcbReceive | 1,4 % |
| KeAcquireInStackQueuedSpinLock | 1,3 % |
| WfpFindAndRefFlowContext | 1,3 % |
| Navislamia.Game.Network.Connection+<SendLoop>d__50.MoveNext | 1,1 % |
| FindMatchingEntries | 1,1 % |
| Navislamia.Game.Maps.Collision.BlockPolygon.Contains | 1,1 % |
| Navislamia.Game.Services.SkillCastService.ProcessPeriodicStates | 0,9 % |
| TcpDequeueTcbSend | 0,9 % |
| Navislamia.Game.Network.Connection+<SendBatchAsync>d__51.MoveNext | 0,9 % |
| StreamGetCalloutAndDataContexts | 0,8 % |
| IopCompleteIrpInFileObjectList | 0,8 % |
| KzRaiseIrql | 0,8 % |
| AfdTLCompleteBufferUserReceive | 0,8 % |
| Navislamia.Game.Network.Security.Rc4Cipher.Code | 0,8 % |
| KeReleaseInStackQueuedSpinLock | 0,8 % |
| System.Threading.Channels.SingleConsumerUnboundedChannel`1+UnboundedChannelWriter[Navislamia.Game.Network.Connection+Outgoing].TryWrite | 0,7 % |
| WSASend | 0,7 % |
| System.Collections.Generic.Dictionary`2[System.Int64,System.UInt32].FindValue | 0,7 % |
| NdisAcquireRWLockRead | 0,7 % |
| KfdClassifyFast | 0,7 % |

</details>

## Goulets détectés

- **250 clients** — 1 bot(s) hors jeu à la fin de l'étape (voir les problèmes).
- **500 clients** — 1 bot(s) hors jeu à la fin de l'étape (voir les problèmes).
- **500 clients** — file du pool de threads jusqu'à 149 éléments.
- **500 clients** — la boucle « combat » dépasse son intervalle (112 ms pour 100 ms).
