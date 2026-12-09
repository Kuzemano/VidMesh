# VidMesh: everything you need to know

This file explains the whole project: what it does, how the pieces talk to each other, what every class is for, and how to run the live demo. It describes the code on the branch `refactor/simplify` (the simplified version). If you are on `main`, there are three extras that are not described here: a disk scrubber, a `/chunks/stats` endpoint, and a Gateway "warm-up" that keeps playing a video that was already opened while the Coordinator is down. Check with `git branch --show-current`.

Read in this order: **1 (the idea)**, **3 (the flows)**, **9 (the demo)**. Use the rest as reference.

---

## Contents
1. [The idea in one minute](#1-the-idea-in-one-minute)
2. [The four parts and what each one owns](#2-the-four-parts-and-what-each-one-owns)
3. [The flows, step by step](#3-the-flows-step-by-step)
4. [The data: SQLite tables and files on disk](#4-the-data-sqlite-tables-and-files-on-disk)
5. [Every endpoint](#5-every-endpoint)
6. [Every class, project by project](#6-every-class-project-by-project)
7. [.NET concepts used in the code](#7-net-concepts-used-in-the-code)
8. [Settings and numbers](#8-settings-and-numbers)
9. [How to run it and demo it](#9-how-to-run-it-and-demo-it)
10. [Questions you will be asked, with answers](#10-questions-you-will-be-asked-with-answers)
11. [Limits and honest weaknesses](#11-limits-and-honest-weaknesses)
12. [Where things are in the repo](#12-where-things-are-in-the-repo)

---

## 1. The idea in one minute

You upload a video. The system does **not** keep it as one file on one machine. It:

1. **cuts it into pieces** of about 4 seconds (called *segments* or *chunks*) with ffmpeg;
2. **names every piece by its own SHA-256 hash**, a 64-character fingerprint of its bytes;
3. **stores each piece on 3 different machines** (called *storage nodes*);
4. **remembers where every piece is** in a SQLite database.

To watch the video, a player asks the **Gateway** for a playlist (a text file listing the pieces in order). Then it asks for the pieces one by one. For each piece the Gateway finds a node that holds it, downloads it, **re-hashes the bytes to check nothing is corrupt**, and passes it on. If a node is dead, slow or returns bad data, the Gateway silently tries another copy.

If a node dies, a **repair loop** notices that some pieces now have only 2 live copies and orders another node to make a third copy.

The idea comes from BitTorrent (pieces, hashes, a tracker that knows where pieces are). The difference: every machine is ours, so there are no strangers to defend against.

**The one-line version for an examiner:** *"A video is split into hashed pieces, each stored on three nodes. The Gateway verifies each piece and fails over between copies. A repair loop restores the three copies when a node dies."*

### Words you will use
| Word | Meaning |
|---|---|
| **Chunk / segment** | One ~4 s piece of the video, a `.ts` file of roughly 0.5 to 3 MB |
| **Hash** | SHA-256 of the chunk's bytes, as 64 lowercase hex characters. It is the chunk's **name** and its **integrity check** |
| **Content-addressed** | Stored under a name derived from the content. Identical content gets the same name, so it is stored only once |
| **Node** | A storage server holding chunks on its own disk |
| **Copy / replica** | One stored instance of a chunk on one node. The target is 3 per chunk |
| **HLS** | HTTP Live Streaming: a video is a playlist (`.m3u8`) plus many small files. Browsers play it with the hls.js library |
| **Manifest** | The ordered list of a video's segments (index, hash, duration). The Gateway turns it into the HLS playlist |
| **Heartbeat** | A small "I'm alive" message a node sends every 5 seconds |
| **Registry** | The Coordinator's in-memory list of nodes and when each was last heard from |
| **Failover** | Trying another copy when the first one fails |
| **Repair** | Re-creating missing copies so each chunk is back to 3 live ones |

---

## 2. The four parts and what each one owns

```
 browser (hls.js) ──upload / list / status──► COORDINATOR :5200 ──► SQLite + ffmpeg
        │                                          │  ▲  register, heartbeats
        │ playlist + chunks                        ▼  │
        └────────────────► GATEWAY :5100 ────► STORAGE NODES :6001-6004 (each has its own disk)
```

| Part | Project | Port | It owns | It never does |
|---|---|---|---|---|
| **Coordinator** | `VidMesh.Coordinator` | 5200 | The database, the list of live nodes, the upload pipeline (ffmpeg, hashing, placement), the repair loop | Serve video to players |
| **Gateway** | `VidMesh.Gateway` | 5100 | The player-facing side: playlist, chunk delivery, hash verification, failover, caches | Touch the database or disks |
| **Storage Node** (×4) | `VidMesh.StorageNode` | 6001 to 6004 | Chunk files on its own disk, heartbeats | Decide anything: it only obeys and reports |
| **Shared library** | `VidMesh.Shared` | none | The request/response classes, the hash helper, the cluster-key check, common startup settings | Run by itself |

The frontend (your friend's job) is a separate web app. It calls the **Coordinator** for upload, list and status, and the **Gateway** for playback. `API-FOR-FRONTEND.md` in the repo root is the contract for that.

### Two rules that explain most of the design
1. **Only the Coordinator decides.** It chooses where chunks go and which repairs happen. Nodes and the Gateway only do what they are told and report what they see. That is why two nodes can never repair the same chunk at once.
2. **Never trust the bytes.** The node hashes what it receives before storing it. The Gateway hashes what it gets before serving it. Replication re-hashes too. A chunk with the wrong hash is never stored and never delivered.

### Who can call what
- **Public endpoints** (the browser calls them): upload, list, status, playlist, chunks.
- **Internal endpoints** (services call each other): node registration, heartbeats, chunk storage on nodes, locations, reports, replication, manifest. These require the header `X-Cluster-Key: <secret>`. The browser never needs the secret.

---

## 3. The flows, step by step

### Flow 1: Upload

```
Browser ──POST /videos (file + title)──► Coordinator
   1. validate (file present, title, looks like a video, enough nodes alive)
   2. save original to  <WorkDir>/<videoId>/input.mp4
   3. INSERT Video row  (status = Processing)
   4. put videoId in the ProcessingQueue
   5. reply 202 Accepted  { videoId, status: "Processing" }          <-- immediately

   ...in the background, the VideoProcessingWorker takes the id from the queue:
   6. ffmpeg cuts the file into ~4 s segments (seg0.ts, seg1.ts, ...) + a playlist with the real durations
   7. PlacementService: take the live nodes, shuffle ONCE
   8. for each segment i:
        hash = SHA-256(bytes)
        PUT /chunks/<hash> to nodes  i, i+1, i+2 (mod number of nodes), all three in parallel
        for each node that answered OK: INSERT OR IGNORE INTO ChunkLocations (hash, nodeId)
        if fewer than 2 copies stored  -> the whole video FAILS
   9. in ONE transaction: insert all Segment rows, set SegmentCount and Duration, Status = Ready
  10. delete the work folder

Browser polls GET /videos/{id} until status is "Ready" or "Failed"
```

Why each step is the way it is:
- **202 right away (step 5):** processing takes seconds to minutes, and a browser request can't wait that long. The frontend shows "processing" and polls.
- **Queue + one worker (steps 4 and 6):** ffmpeg uses a lot of CPU. One video at a time keeps the machine responsive. The queue holds only ids; the file is on disk and the details are in SQLite.
- **Shuffle once, then rotate (step 7 and 8):** segment 0 goes to nodes A,B,C, segment 1 to B,C,D, and so on. Over a whole video this spreads the chunks evenly over all nodes, and every chunk lands on three *different* nodes.
- **Ready needs 2 copies, not 3 (step 8):** if one node happens to be down during an upload, the upload still succeeds. The repair loop adds the third copy later.
- **One transaction (step 9):** the segment rows are written only at the end together with `Ready`. So a half-built manifest can never be seen. Until the end the video has no segments at all.
- **Failure handling:** any exception marks the video `Failed` with a readable reason (for example "not enough storage nodes alive"). The work folder is always deleted.
- **Restart recovery:** the queue lives in memory. When the Coordinator starts, any video still marked `Processing` is marked `Failed` ("coordinator restarted during processing"), so the user sees what happened and can upload again.

### Flow 2: Playback

```
Player ──GET /watch/<videoId>/index.m3u8──► Gateway
   Gateway: ManifestCache -> (miss) GET /videos/{id}/manifest from the Coordinator (cluster key)
   Gateway builds the playlist:   #EXTINF:4.000,   /chunks/<hash>.ts   ... #EXT-X-ENDLIST
Player ──GET /chunks/<hash>.ts──► Gateway          (once per segment, in order)
   1. ChunkCache hit?  -> return it                              (X-Served-By: cache)
   2. ask the Coordinator: GET /chunks/<hash>/locations          (live nodes only)
   3. shuffle the copies, then for each node:
        GET node/chunks/<hash>
          404            -> report "missing" to the Coordinator, try the next
          error/timeout  -> try the next
          200            -> re-hash the bytes
                              mismatch -> report "hash mismatch", try the next
                              match    -> put in ChunkCache, return it   (X-Served-By: node-2)
   4. no copy worked -> 502 { "error": ... }
```

Details worth knowing:
- The playlist's chunk URLs start with `/chunks/...`, so they resolve against whatever host and port the playlist came from.
- URLs end in `.ts` because ffmpeg and some players refuse segment URLs without a file extension. The endpoint accepts both `<hash>` and `<hash>.ts`.
- **Manifest cache forever:** a Ready video's manifest never changes, so each is cached once.
- **Chunk cache:** verified chunks stay in memory (200 MB limit, 10 minutes sliding), so seeking and replays don't hit the nodes.
- **Random order of copies** spreads the load across the three replicas.
- **Reports are fire-and-forget:** the player never waits for them.
- **Headers:** `Cache-Control: public, max-age=31536000, immutable` (a chunk's name is its hash, so its content can never change) and `X-Served-By` (which node or the cache delivered it). That header is how you *show* failover in a demo.

### Flow 3: A node dies and the system heals

```
t=0     node-3 stops
t≈0     a player request to node-3 fails -> the Gateway tries the next copy; the viewer notices nothing
t<30s   the Coordinator still counts node-3 as alive (last heartbeat < 30 s ago)
t=30s   node-3 counts as DEAD  (computed on read: now - lastSeen >= 30 s)
t≤35s   NodeMonitor logs "node-3 is DEAD"
every 10 s, RepairService:
   1. find chunks of READY videos whose LIVE copies < 3 (and >= 1, so there is something to copy from)
   2. for each: pick a random live holder as the source, and the live non-holder with the fewest chunks as the target
   3. Coordinator -> target node: POST /replicate { hash, sourceNode }
   4. the target downloads from the source, HASHES it, stores it
   5. Coordinator inserts the new ChunkLocation row
   log: "repair: 12 chunks short of copies, 12 copied, 0 failed"
t=...   node-3 returns: it registers with its chunk list -> "node-3 is ALIVE again"
        some chunks now have 4 copies. That is accepted; extra copies are not trimmed.
```

### Flow 4: A bad copy is found (corruption or a missing file)

The Gateway hashes every chunk it fetches. On a mismatch or a 404 it calls `POST /chunks/{hash}/report` on the Coordinator. The Coordinator then:
1. deletes that `ChunkLocation` row (so nobody is sent to that copy again),
2. tries to delete the bad file on the node (best effort),
3. and the next repair pass sees one copy fewer and makes a new good one.

### Flow 5: Everything restarts

- **A node restarts:** it scans its disk and registers with its full chunk list. The Coordinator *reconciles* its database with that list (adds rows for chunks it didn't know about, removes rows for chunks the node no longer has). The node is the authority about its own disk.
- **The Coordinator restarts:** its node list (memory) is empty. Each node's next heartbeat gets **404 "unknown node"**, so the node registers again, and within about 5 seconds the list is rebuilt. The videos and chunk locations are in SQLite and survive. This is why the node list can safely live only in memory.
- **For about 5 seconds after a Coordinator restart:** no nodes are known, so uploads get `503 not enough storage nodes`, and the Gateway can't look up an uncached chunk.

### Flow 6: Startup of a node

```
HeartbeatService:  register (retry every 3 s until the Coordinator accepts)
                   -> heartbeat every 5 s
                   -> on 404 "unknown node": register again
```
A node that can't reach the Coordinator keeps serving chunks and keeps trying. It never crashes because of that.

---

## 4. The data: SQLite tables and files on disk

The Coordinator's database is a single file (`coordinator.db`, in WAL mode so readers and writers don't block each other). It is created automatically with `EnsureCreated()`. **Changing an entity does not change an existing file:** delete the `.db`, `-wal` and `-shm` files to start fresh.

### Tables

**Videos**
| Column | Meaning |
|---|---|
| `Id` | Time-ordered GUID (`Guid.CreateVersion7()`) as 32 hex characters |
| `Title` | Up to 200 characters |
| `Status` | `Processing`, `Ready` or `Failed`, stored as readable text |
| `SegmentCount`, `DurationSeconds` | Filled in when the video becomes Ready |
| `CreatedAt` | UTC `DateTime` (not `DateTimeOffset`, because SQLite can't sort that) |
| `Error` | Why it failed, otherwise null |

**Segments** (primary key: `VideoId` + `Index`)
| Column | Meaning |
|---|---|
| `VideoId`, `Index` | Which video, and the position (starting at 0) |
| `Hash` | SHA-256 of the chunk. **Not unique**: the same chunk can appear in two videos |
| `Duration`, `SizeBytes` | Real values from ffmpeg and the file |

Deleting a video cascades to its segments.

**ChunkLocations** (primary key: `Hash` + `NodeId`)
| Column | Meaning |
|---|---|
| `Hash` | The chunk |
| `NodeId` | A node that holds a copy |

It has **no foreign key to Segments** on purpose: chunks are sent to nodes *before* the segment rows exist.

### What is in memory (and why)
| Data | Where | Why |
|---|---|---|
| Videos, segments, chunk locations | **SQLite** | They are facts that must survive a restart |
| Which nodes are alive right now | **Memory** (`NodeRegistry`) | It changes every 5 s and is worthless after a restart. Nodes rebuild it within one heartbeat |
| The queue of videos to process | **Memory** (`ProcessingQueue`) | Recovered by marking stale `Processing` videos as `Failed` |
| Manifests and verified chunks in the Gateway | **Memory** | Caches |

### Files on disk
- **A node:** `<DataPath>/ab/cd/<64-char-hash>`. The first four hex characters become two folder levels, so no single folder gets huge.
- **The Coordinator, while processing:** `<WorkDir>/<videoId>/input.mp4` and `segments/seg0.ts ...`. Deleted when processing ends, whether it succeeded or failed.

---

## 5. Every endpoint

All errors from our own endpoints have one shape: `{ "error": "message" }`. A few errors come from the framework itself (for example a malformed upload) and may have an empty body: check the status code first.

### Coordinator (port 5200)
| Method and path | Who calls it | Key? | Purpose | Results |
|---|---|---|---|---|
| `POST /videos` | browser | no | Upload (`multipart/form-data`: `file` + `title`) | 202, 400, 413, 503 |
| `GET /videos` | browser | no | All videos, newest first | 200 |
| `GET /videos/{id}` | browser | no | One video. Poll until `Ready` or `Failed`. `playbackUrl` appears when Ready | 200, 404 |
| `GET /videos/{id}/manifest` | Gateway | **yes** | Ordered segment list of a Ready video | 200, 404, 409 |
| `GET /nodes` | anyone | no | All nodes with `alive`, last seen, free space, chunk count | 200 |
| `POST /nodes/register` | node | **yes** | A node announces itself and its chunk list | 200, 400 |
| `POST /nodes/heartbeat` | node | **yes** | "I'm alive" | 200, 400, 404 (unknown node) |
| `GET /chunks/{hash}/locations` | Gateway | **yes** | Live nodes holding this chunk | 200, 400, 404 |
| `POST /chunks/{hash}/report` | Gateway | **yes** | "This copy is missing or corrupt" | 202, 400 |

### Gateway (port 5100)
| Method and path | Purpose | Results |
|---|---|---|
| `GET /watch/{videoId}/index.m3u8` | The HLS playlist. This URL is the video's `playbackUrl` | 200, 404, 409 (not ready), 503 (Coordinator down) |
| `GET /chunks/{hash}` or `{hash}.ts` | One verified segment, with `X-Served-By` | 200, 400, 404, 502 |

### Storage node (ports 6001 to 6004), all need the key
| Method and path | Purpose | Results |
|---|---|---|
| `PUT /chunks/{hash}` | Store a chunk (raw bytes). The node verifies the hash itself | 201 stored, 200 already had it, 400, 413, 422 hash mismatch, 507 disk full |
| `GET /chunks/{hash}` | Download a chunk (`video/mp2t`) | 200, 400, 404 |
| `DELETE /chunks/{hash}` | Delete a chunk. Safe to repeat | 204, 400 |
| `GET /chunks` | List stored hashes | 200 |
| `POST /replicate` | "Fetch this chunk from that node, verify it, store it" | 200, 400, 422, 502, 507 |

Every service also serves `/openapi/v1.json` and the test page `/scalar`.

---

## 6. Every class, project by project

### VidMesh.Shared (used by all three services)

| File | What it is |
|---|---|
| `Contracts/*.cs` | Small `record` classes that are the JSON messages: `RegisterNodeRequest`, `HeartBeatRequest`, `NodeStatusDto`, `VideoDto`, `UploadAcceptedDto`, `SegmentDto`, `ManifestDto`, `ChunkLocationDto`, `ReportChunkRequest`, `ReplicateRequest`, `ErrorResponse`, and the `VideoStatus` enum. Having them in one place means a sender and a receiver can't disagree |
| `Hashing/ChunkHash.cs` | `Compute(bytes)` gives the lowercase 64-char SHA-256. `IsValid(string)` accepts only 64 lowercase hex characters (so `../../x` can never reach a file path). `Matches(bytes, expected)` is "hash it and compare". `ComputeAsync(stream)` hashes a stream |
| `Security/ClusterOptions.cs` | The setting `Cluster:Key` (the shared secret) and the header name `X-Cluster-Key` |
| `Security/ClusterKeyFilter.cs` | **Receiving side.** An endpoint filter that returns 401 unless the header matches the secret. It compares in constant time (`FixedTimeEquals`) and refuses everything if no key is configured |
| `Security/ClusterKeyExtensions.cs` | `.RequireClusterKey()`, which attaches the filter to one endpoint or a whole group |
| `Security/ClusterKeyHandler.cs` | **Sending side.** A `DelegatingHandler` that adds `X-Cluster-Key` to every outgoing request of the clients it is attached to. It replaces any header already there |
| `Hosting/ServiceDefaults.cs` | `AddVidMeshDefaults()` (before `Build`) and `UseVidMeshDefaults()` (after). Registers: enums as strings in JSON, the cluster key and its handler, OpenAPI, and CORS from `Cors:AllowedOrigins` (exposing `X-Served-By`). Adds a global error handler returning `500 { "error": "internal error" }` without a stack trace, keeps real 4xx statuses from bad requests, and serves `/openapi/v1.json` |

### VidMesh.StorageNode

| File | What it does |
|---|---|
| `Program.cs` | Registers the services and maps the endpoints. Creates the `ChunkStore` at startup so a bad data path fails immediately |
| `Options/NodeOptions.cs` | This node's settings: `Id`, `PublicAddress`, `DataPath`, `CoordinatorUrl`, `HeartbeatSeconds`, `MaxChunkMb`, `MinFreeSpaceMb` |
| `Services/ChunkStore.cs` | **The only class that touches chunk files.** See below |
| `Services/SaveResult.cs` | The four outcomes of a save: `Created`, `AlreadyExists`, `HashMismatch`, `DiskFull` |
| `Services/CoordinatorClient.cs` | HTTP client the node uses to call `register` and `heartbeat`. Never throws for "Coordinator is down": it returns false/`Failed` |
| `Services/HeartbeatResult.cs` | `Ok`, `UnknownNode`, `Failed` |
| `Services/HeartbeatService.cs` | A `BackgroundService`: register with retries, then heartbeat every 5 s, re-register on 404 |
| `Endpoints/ChunkEndpoints.cs` | `PUT/GET/DELETE /chunks/{hash}` and `GET /chunks`, all behind the cluster key |
| `Endpoints/ReplicationEndpoints.cs` | `POST /replicate` and the `"peers"` HTTP client used to download from another node |

**`ChunkStore` in detail** (worth understanding):
- **Path:** `DataPath/ab/cd/<hash>`. `PathFor` throws on any string that isn't a valid hash, which is the last defence against path traversal.
- **`SaveAsync` order:** already exists? then `AlreadyExists`. Not enough free space? then `DiskFull`. Hash of the bytes doesn't match the name? then `HashMismatch`. Otherwise write to a **temp file** next to the final one, flush to disk, then **rename** it (atomic). A crash mid-write leaves only a `.tmp` file, never a half-written chunk. Old `.tmp` files are deleted at startup.
- **Two simultaneous PUTs of the same chunk:** each uses its own unique temp name; one rename wins and the other reports `AlreadyExists`.
- **`OpenRead`:** a `FileStream` opened with `FileShare.Read | FileShare.Delete`, so a delete during a download doesn't fail and the reader still gets all its bytes.
- **`Count`:** kept in memory so heartbeats don't scan the disk.

### VidMesh.Coordinator

| File | What it does |
|---|---|
| `Program.cs` | Registers everything and maps the endpoints. Refuses to start if the connection string is missing |
| `Options/CoordinatorOptions.cs` | All settings (see section 8) |
| `Database/Video.cs`, `Segment.cs`, `ChunkLocation.cs` | The three table classes |
| `Database/CoordinatorDb.cs` | The EF Core `DbContext`: keys, indexes, the cascade, the UTC date fix |
| `Database/DatabaseInitializer.cs` | At startup: creates the folder, creates the tables if the file is new, turns on WAL, logs the full path |
| `Services/NodeRegistry.cs` | In-memory list of nodes. `Register`, `Heartbeat` (false if unknown), `IsAlive`, `GetAlive`, `GetAll`. **"Alive" is computed when asked:** `now − lastSeen < 30 s`. It uses the Coordinator's own clock, never the node's |
| `Services/NodeMonitor.cs` | Every 5 s compares the node list with the last look and logs `node-X is DEAD` and `node-X is ALIVE again` |
| `Services/ProcessingQueue.cs` | A `Channel<string>` of video ids. `Enqueue` never blocks; `ReadAllAsync` waits for items without holding a thread |
| `Services/FfmpegSegmenter.cs` | Runs ffmpeg and parses its playlist. See below |
| `Services/PlacementService.cs` | `CreatePlan()` shuffles the live nodes once; `PlacementPlan.NodesFor(i)` returns nodes `i, i+1, i+2` (mod n), always different nodes |
| `Services/NodeClient.cs` | HTTP client for talking to nodes: `PutChunkAsync`, `DeleteChunkAsync`, `ReplicateAsync`. A dead node returns `false`, never an exception |
| `Services/VideoProcessingWorker.cs` | **The upload pipeline** (flow 1). Also marks stale `Processing` videos `Failed` at startup |
| `Services/RepairService.cs` | **The repair loop** (flow 3), every 10 s |
| `Endpoints/VideoEndpoints.cs` | Upload, list, get, manifest |
| `Endpoints/NodeEndpoints.cs` | Register (with database reconcile), heartbeat, list nodes |
| `Endpoints/ChunkEndpoints.cs` | Locations (live holders only) and the bad-copy report |

**`FfmpegSegmenter` in detail.** The ffmpeg arguments, and why:
- `-c:v libx264 -preset veryfast -pix_fmt yuv420p`: H.264 plays everywhere; some inputs use colour formats browsers can't decode.
- `-force_key_frames "expr:gte(t,n_forced*4)"` + `-sc_threshold 0`: a keyframe exactly every 4 s and none at scene cuts, so every segment starts cleanly and they come out evenly sized. (`-c copy` would give uneven pieces.)
- `-vf scale=trunc(iw/2)*2:trunc(ih/2)*2`: H.264 needs even width and height.
- `-map 0:v:0 -map 0:a:0?`: first video track and, if present, the first audio track.
- `-f hls -hls_time 4 -hls_playlist_type vod`: write `segN.ts` files and a playlist.
- The real durations are **read from `#EXTINF` lines** in ffmpeg's playlist (the last segment is shorter). They are parsed with `CultureInfo.InvariantCulture`, because on a machine with Macedonian regional settings the decimal separator is a comma and parsing would break.
- ffmpeg's error output is read **while it runs**. If nobody reads it, the pipe buffer fills and ffmpeg freezes forever.
- Timeout (10 minutes) and cancellation kill the whole process tree.

**`RepairService` in detail.** Each pass: (1) load chunk locations, but only for chunks used by a **Ready** video, so repair never races an upload in progress; (2) group by hash and split each chunk's holders into all holders and **live** holders; (3) select chunks with at least 1 and fewer than 3 live copies, most endangered first; (4) plan up to 50 copies: source = random live holder, target = live node that doesn't hold it, with the fewest chunks (its "load" is bumped as orders are assigned, so a big repair spreads out); (5) run them 4 at a time; (6) insert a `ChunkLocation` row for each success. Chunks with **no** live copy are only logged as a warning, because nothing can be copied from nobody.

### VidMesh.Gateway

| File | What it does |
|---|---|
| `Program.cs` | Registers the services, maps the two endpoints |
| `Options/GatewayOptions.cs` | `CoordinatorUrl`, `NodeTimeoutSeconds` (3), `ChunkCacheMb` (200) |
| `Services/CoordinatorClient.cs` | Asks the Coordinator for manifests and chunk locations, and sends reports. Returns a status (`Ok`, `NotFound`, `NotReady`, `Unavailable`) instead of throwing. Also registers the `"nodes"` HTTP client with the per-node timeout |
| `Services/ManifestCache.cs` | Remembers manifests forever (only successful lookups) |
| `Services/ChunkCache.cs` | A size-limited `MemoryCache` of **verified** chunks |
| `Services/ChunkFetcher.cs` | **Flow 2, step 3.** Cache, then locations, then the copies in random order with verification and failover |
| `Services/PlaylistBuilder.cs` | Manifest to `.m3u8` text. `TARGETDURATION` is the ceiling of the longest segment; durations use `InvariantCulture` |
| `Endpoints/WatchEndpoints.cs` | `GET /watch/{id}/index.m3u8` |
| `Endpoints/ChunkEndpoints.cs` | `GET /chunks/{hash}` with `X-Served-By` and immutable caching headers |

---

## 7. .NET concepts used in the code

You don't need all of these, but you should recognize them.

| Concept | Where | What it means |
|---|---|---|
| **Minimal API** | every `Endpoints/*.cs` | Endpoints are plain methods mapped with `MapGet`, `MapPost`... No controller classes. `MapGroup("/chunks")` applies shared settings to several endpoints |
| **`TypedResults`** | endpoint returns | Strongly typed results such as `TypedResults.Ok(...)`, `TypedResults.Json(...)` |
| **Endpoint filter** | `ClusterKeyFilter` | Code that runs before an endpoint and can reject the request (here: 401) |
| **`DelegatingHandler`** | `ClusterKeyHandler` | Middleware for *outgoing* `HttpClient` calls. Adds the secret header so call sites can't forget it |
| **Typed `HttpClient`** | `NodeClient`, `CoordinatorClient` | A class that wraps `HttpClient` with a base config. Registered with `AddHttpClient<T>()` so connections are pooled |
| **Dependency injection** | `Program.cs` | You register services (`AddSingleton`, `AddScoped`, `AddHostedService`) and the framework passes them to constructors. **Primary constructors** (`class X(A a, B b)`) are used throughout |
| **Singleton vs scoped** | `NodeRegistry` (singleton), `CoordinatorDb` (scoped) | One instance for the app vs one per request. A `DbContext` is not thread-safe, so background services create their own scope with `IServiceScopeFactory` |
| **`BackgroundService`** | `HeartbeatService`, `NodeMonitor`, `VideoProcessingWorker`, `RepairService` | A loop that runs for the life of the app. Every loop has a `try/catch`, because an unhandled exception in one stops the **whole** app |
| **`PeriodicTimer`** | loops | An async "tick every N seconds" |
| **`Channel<T>`** | `ProcessingQueue` | A thread-safe producer/consumer queue |
| **Options pattern** | `NodeOptions`, `CoordinatorOptions`... | A settings class bound from `appsettings.json` or environment variables; `Node__Id` in an env var is `Node:Id` in config |
| **EF Core + SQLite** | `CoordinatorDb` | The ORM. `EnsureCreated()` makes the tables. `INSERT OR IGNORE` (raw SQL) records a copy without failing on a duplicate |
| **`TimeProvider`** | `NodeRegistry`, worker | An injectable clock, so a test can pretend 30 seconds passed |
| **`FileStream` / `FileShare.Delete`** | `ChunkStore` | A handle on an open file. `FileShare.Delete` lets another process delete the file while it is being read |
| **Atomic rename** | `ChunkStore.SaveAsync` | Write to a temp file then `File.Move`: readers see either the whole file or nothing |
| **`SearchValues<char>`** | `ChunkHash` | A fast prebuilt lookup used to check "only hex characters" |
| **`Guid.CreateVersion7()`** | video ids | A GUID that starts with a timestamp, so ids sort by upload time |
| **OpenAPI + Scalar** | `/openapi/v1.json`, `/scalar` | The machine-readable API description and the web page for trying endpoints |
| **CORS** | `ServiceDefaults` | Lets the frontend (another port) call the API. If `Cors:AllowedOrigins` is empty, nothing is allowed |
| **Antiforgery** | `POST /videos` | Minimal APIs require an antiforgery token for form uploads by default. `.DisableAntiforgery()` is needed (there are no cookies or logins here) |
| **Two upload limits** | `VideoEndpoints` | Kestrel (`RequestSizeLimit`) and the form parser (`RequestFormLimits`) each have their own size limit. Both are raised to `MaxUploadMb` |

---

## 8. Settings and numbers

Settings come from `appsettings.json` and environment variables. In Docker they are set in `docker-compose.yml`; the secret comes from `.env`.

| Setting | Default | Meaning |
|---|---|---|
| `Cluster:Key` (env `CLUSTER_KEY` in `.env`) | none | The shared secret. Must be identical in every service |
| `Coordinator:ReplicationFactor` | 3 | Copies wanted per chunk |
| `Coordinator:MinCopiesForReady` | 2 | Copies needed per segment before a video is Ready |
| `Coordinator:NodeDeadAfterSeconds` | 30 | No heartbeat for this long = dead |
| `Coordinator:RepairIntervalSeconds` | 10 | How often repair runs |
| `Coordinator:RepairBatchSize` / `RepairParallelism` | 50 / 4 | Copies planned per pass / run at once |
| `Coordinator:MaxUploadMb` | 500 | Largest accepted upload |
| `Coordinator:FfmpegTimeoutMinutes` | 10 | ffmpeg is killed after this |
| `Coordinator:PublicGatewayUrl` | `http://localhost:5100` | Used to build `playbackUrl`. Must be an address the **browser** can reach |
| `Node:HeartbeatSeconds` | 5 | Heartbeat interval |
| `Node:MaxChunkMb` / `MinFreeSpaceMb` | 20 / 100 | Largest chunk / free space to keep |
| `Gateway:NodeTimeoutSeconds` | 3 | Wait this long for one node before trying the next |
| `Gateway:ChunkCacheMb` | 200 | Memory for verified chunks |
| `Cors:AllowedOrigins` | empty | Which frontend addresses may call the APIs |

**Why these numbers:**
- **5 s heartbeat, 30 s to dead:** six missed heartbeats before declaring death. A single slow moment doesn't cause a false alarm.
- **3 copies, Ready at 2:** three survives two failures; requiring only two to publish means one dead node doesn't block uploads.
- **4 s segments:** playback starts quickly and a lost chunk is small, without too many files. (HLS commonly uses 2 to 10 s.)
- **3 s per-node timeout:** long enough for a 1 to 3 MB chunk, short enough that one slow node doesn't stall the player.

---

## 9. How to run it and demo it

### Before you start
- **Docker Desktop is running** (Windows) or Docker/Podman is installed (Linux).
- `.env` exists in the repo root and has `CLUSTER_KEY=...`. On a fresh clone: `cp .env.example .env`.
- A test video exists: `samples/test.mp4`. It is git-ignored. Make one if it is missing:
  ```
  ffmpeg -f lavfi -i testsrc=duration=60:size=1280x720:rate=30 -f lavfi -i sine=frequency=440:duration=60 -c:v libx264 -pix_fmt yuv420p -c:a aac samples/test.mp4
  ```
- Check the branch: `git branch --show-current`.

### Start and stop
```powershell
docker compose up --build        # from the repo root. First build takes a couple of minutes
docker compose down              # stop. Videos are kept in volumes
docker compose down -v           # stop AND delete all videos and chunks
```
Six containers start: `coordinator`, `gateway`, `node1`, `node2`, `node3`, `node4`.

### Pages worth having open
| Address | What |
|---|---|
| <http://localhost:5200/scalar> | Coordinator test page (upload here) |
| <http://localhost:5100/scalar> | Gateway test page |
| <http://localhost:5200/nodes> | Which nodes are alive |
| <http://localhost:5200/videos> | All videos and their status |

### The demo script (about 3 minutes)
Say what you are doing as you do it. The sentence in *italics* is what to say.

**1. Show the cluster is up.**
Open `http://localhost:5200/nodes`. *"There are four storage nodes, all alive. Each one sends a heartbeat every 5 seconds."*

**2. Upload a video.**
Either in Scalar (`POST /videos`, choose `samples/test.mp4`, any title), or in a terminal:
```powershell
curl.exe -F "file=@samples/test.mp4" -F "title=Demo" http://localhost:5200/videos
```
*"The Coordinator answers 202 immediately and processes it in the background."*
Copy the `videoId` from the answer.

**3. Show the processing.**
In another terminal: `docker compose logs -f coordinator`. You will see the video accepted, ffmpeg cutting it into about 15 segments, and `Video ... is READY: 15 segments ... 45 copies stored`.
*"It was cut into 15 pieces. Each piece was hashed and stored on 3 nodes, so 45 stored copies."*
Open `http://localhost:5200/videos/<videoId>` and show `"status": "Ready"` and the `playbackUrl`.

**4. Play it.**
Copy the `playbackUrl` (`http://localhost:5100/watch/<id>/index.m3u8`). Play it in VLC (*Media, Open Network Stream*), in the [hls.js demo](https://hlsjs.video-dev.org/demo/), or in the frontend. If you use a browser, open the network tab and click a `.ts` request: the response header **`X-Served-By`** names the node that delivered it.
*"The player only sees an ordinary stream. The Gateway is picking a node for every piece and checking its hash."*

**5. Kill a node while it plays.**
```powershell
docker stop node3
```
*"I just killed a node. The video keeps playing, because every piece exists on two other nodes."*
In the network tab you will see `X-Served-By` values change to other nodes.

**6. Show the system healing.**
Watch `docker compose logs -f coordinator`. After about 30 seconds: `node-3 is DEAD`. Then within 10 seconds: `repair: N chunks short of copies, N copied, 0 failed`.
Open `http://localhost:5200/nodes`: node-3 shows `alive: false`.
*"After 30 seconds without a heartbeat the Coordinator declares it dead. The repair loop found every chunk that dropped to two copies and told another node to copy it. The nodes verify the hash before storing."*

**7. Bring it back (optional).**
```powershell
docker start node3
```
The log shows `node-3 is ALIVE again`. *"It registered with its chunk list and rejoined."*

### Optional extra: show corruption handling
Corrupt a stored chunk and play the video: the Gateway detects the wrong hash, serves another copy, and reports the bad one (log: `returned corrupt data for chunk`), then repair makes a fresh copy. For example:
```powershell
docker exec node1 sh -c "f=\$(find /data/chunks -type f | head -1); echo corrupt >> \$f; echo \$f"
```
Then play the video again from the start. I have not run this exact command; if it fails, check the node's data path (`Node__DataPath: /data/chunks` in `docker-compose.yml`).

### If something goes wrong during the demo
| Symptom | Likely cause | Fix |
|---|---|---|
| Upload returns `503 not enough storage nodes` | Nodes haven't registered yet (the first 5 s after startup or after a Coordinator restart) | Wait 5 to 10 s and retry. Check `/nodes` |
| Status goes `Failed` with "ffmpeg ..." | Not a valid video, or ffmpeg missing | Use `samples/test.mp4`. In Docker ffmpeg is in the image |
| Status stays `Processing` forever | The Coordinator restarted mid-upload (the queue is in memory) | Upload again. A restart marks it `Failed` |
| Playback fails with CORS errors | The frontend's address isn't in `Cors:AllowedOrigins` | Set `FRONTEND_ORIGIN` in `.env`, restart |
| `playbackUrl` shows `localhost` but the browser is on another machine | `PUBLIC_GATEWAY_URL` is wrong | Set it to the Docker machine's IP in `.env` |
| `401 missing or invalid cluster key` | Keys differ between services | One `.env` value feeds all containers: check it, restart |
| `docker compose up` says `set CLUSTER_KEY` | No `.env` file | `cp .env.example .env` |
| A container name is already in use | Old containers | `docker compose down` first |

### Moving the demo to another machine (for example your Fedora laptop)
**With internet:** `git clone` the repo, `cp .env.example .env`, `docker compose up --build`.

**Without internet (USB stick):** on the machine that has the built images:
```bash
docker compose build
docker save -o vidmesh-images.tar vidmesh/coordinator vidmesh/gateway vidmesh/storage-node   # about 265 MB
```
Copy `vidmesh-images.tar`, `docker-compose.yml`, `.env` and `samples/test.mp4` to the other machine, then there:
```bash
docker load -i vidmesh-images.tar
docker compose up --no-build
```
Notes:
- Both machines must have the same CPU architecture (`uname -m`).
- Fedora ships Podman, not Docker. Either install Docker Engine, or use `podman compose` and `podman stop node3`. With bind mounts you'd need `:Z` on SELinux, but this project uses named volumes, which work as they are.
- **Rehearse on the laptop beforehand,** with Wi-Fi off, so you know the offline route works.
- `.env` and `test.mp4` are git-ignored, so carry them yourself.

### Running without Docker (6 terminals)
From `backend/`, in separate terminals. You need ffmpeg on your PATH.
```bash
dotnet run --project src/VidMesh.Coordinator --urls http://localhost:5200 --Cluster:Key=dev-secret
dotnet run --project src/VidMesh.Gateway --urls http://localhost:5100 --Gateway:CoordinatorUrl=http://localhost:5200 --Cluster:Key=dev-secret
dotnet run --project src/VidMesh.StorageNode --urls http://localhost:6001 --Node:Id=node-1 --Node:PublicAddress=http://localhost:6001 --Node:DataPath=./data/node1 --Node:CoordinatorUrl=http://localhost:5200 --Cluster:Key=dev-secret
```
Repeat the last one for nodes 2 to 4 with ports 6002 to 6004. Kill a node with Ctrl+C in its terminal.

---

## 10. Questions you will be asked, with answers

**Why is the hash the name?** It gives two things at once: the name never changes (content can't change without the name changing), and anyone can verify the bytes by hashing them. It also stores identical chunks only once.

**Why is a video Ready at 2 copies, not 3?** So one dead node doesn't block uploads. Repair adds the third copy afterwards.

**Why does only the Coordinator decide repairs?** Then two nodes can never repair the same chunk at once, and there is one place with the full picture.

**Why is "who is alive" in memory but "where chunks are" in SQLite?** Liveness changes every 5 s and is worthless after a restart, so persisting it is pointless. Locations are facts that must survive. After a restart, nodes re-register by themselves.

**Why does the Gateway re-hash every chunk?** Never trust a node. A corrupt or lying node can't get bad bytes to a viewer, and the bad copy gets reported and repaired.

**What does the cluster key protect, and what doesn't it?** It separates our own services from outsiders for internal endpoints. It is a shared password sent over plain HTTP, so it isn't real security against someone sniffing the network. In a real deployment you would use HTTPS and per-service credentials.

**What happens when a node dies mid-playback?** The next request to it fails and the Gateway uses another copy; the viewer sees at most a short pause. After 30 s the Coordinator declares it dead and repair makes new copies.

**What if all three holders of a chunk die?** That chunk is unavailable until one comes back. Repair can't copy from nobody. This is logged as a warning.

**What is your single point of failure?** The one Coordinator. If it's down, uploads stop and the Gateway can only serve what it has cached. The design document lists this as a known limitation.

**Why upload returns 202?** Processing takes seconds to minutes; the browser must not wait. The frontend polls the status.

**Why re-encode with ffmpeg instead of copying?** Copying can only cut at the original's keyframes, so pieces come out uneven. Forcing a keyframe every 4 s makes every segment start cleanly and play on its own.

**Why SQLite and not PostgreSQL?** Only the Coordinator uses a database, so there is one writer. A single file is enough and it removes a container.

**Why Minimal APIs and not controllers?** The services are small (the Gateway has two endpoints). Controller classes would add ceremony without value.

**How did you test it?** By killing real nodes, corrupting real files, restarting the Coordinator, and having ffmpeg decode the whole stream through the Gateway. There is no unit-test project.

**What would you improve?** More than one Coordinator, HTTPS between services, real authentication, adaptive quality (several resolutions), trimming extra copies, deleting videos and cleaning up orphan chunks, and rebalancing when a node is added.

---

## 11. Limits and honest weaknesses

Say these yourself before you are asked.
- **One Coordinator** is a single point of failure.
- **No encryption and no login.** The cluster key is a shared secret over HTTP, meant for a closed network.
- **The processing queue is in memory.** A restart loses queued videos (they are marked `Failed`).
- **One video is processed at a time.** Uploads queue up.
- **No video deletion, no cleanup of orphan chunks,** and extra copies (after a node returns) are not trimmed.
- **No automatic rebalancing** when a new node joins.
- **For about 5 s after a Coordinator restart** the node list is empty.
- **No database migrations.** The schema is created once; changing it means deleting the `.db` file.
- **Single quality** (no adaptive bitrate).
- **The frontend is separate** and not part of this backend.

---

## 12. Where things are in the repo

```
VidMesh/
├── explination.md           this file
├── README.md                short overview and the demo script
├── API-FOR-FRONTEND.md      the contract for your friend's frontend
├── docker-compose.yml       the whole cluster: coordinator, gateway, node1 to node4
├── .env / .env.example      the cluster key and optional addresses (.env is git-ignored)
├── samples/test.mp4         test video (git-ignored)
├── docs/                    the implementation plan and a what/why note per task (git-ignored)
└── backend/
    ├── VidMesh.slnx, global.json, .dockerignore
    └── src/
        ├── VidMesh.Shared/        contracts, hashing, cluster key, common startup
        ├── VidMesh.StorageNode/   chunk files, heartbeats, replication
        ├── VidMesh.Coordinator/   database, registry, upload pipeline, repair
        └── VidMesh.Gateway/       playlist, chunk delivery, verification, caches
```

**Reading order for the code (about an hour):**
1. `VidMesh.Shared/Hashing/ChunkHash.cs` (tiny; the foundation)
2. `VidMesh.StorageNode/Services/ChunkStore.cs` (`SaveAsync`: temp file, then rename)
3. `VidMesh.Coordinator/Services/VideoProcessingWorker.cs` (flow 1, top to bottom)
4. `VidMesh.Gateway/Services/ChunkFetcher.cs` (flow 2)
5. `VidMesh.Coordinator/Services/NodeRegistry.cs` and `RepairService.cs` (flow 3)

You can skip for now: `ServiceDefaults`, the Dockerfiles, CORS, OpenAPI, and the options classes. They are plumbing.

**If you can tell flows 1 and 3 out loud using only the log lines (`READY: 15 segments`, `node-3 is DEAD`, `repair: ... copied`, `ALIVE again`), you understand the project.**
