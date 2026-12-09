# VidMesh

A distributed video storage and streaming system. A video is uploaded, **cut into ~4 second pieces, hashed, and stored
as 3 copies on different nodes**. It is played back through a gateway that fetches every piece from a node,
**verifies its SHA-256**, and survives dead or corrupted nodes. A repair loop restores the 3 copies by itself.

Idea borrowed from BitTorrent (pieces + hashes + a tracker), but all machines are ours: the **Coordinator** is the tracker
and the **Storage Nodes** are the peers. Full design: `opis-na-proektot (1).md`. Build plan and per-task explanations: `docs/`.

```
 browser (hls.js) ──upload/list/status──► Coordinator :5200 ──► SQLite + ffmpeg
        │                                     │  ▲ heartbeats
        │ playlist + chunks                   ▼  │
        └──────────────► Gateway :5100 ──► Storage Nodes :6001-6004 (each its own disk)
```

| Service | Port | Job |
|---|---|---|
| **Coordinator** | 5200 | Accepts uploads, cuts video with ffmpeg, decides where chunks go, tracks which nodes are alive, repairs missing copies. SQLite database |
| **Gateway** | 5100 | What the video player talks to: builds the HLS playlist, fetches chunks from nodes, verifies hashes, fails over between copies |
| **Storage Node** ×4 | 6001-6004 | Stores chunks by hash on its own disk, serves them, sends heartbeats, scrubs its own disk for corruption |

## Run it

Needs Docker (Docker Desktop on Windows, Docker or Podman on Linux).

```bash
cp .env.example .env          # then edit CLUSTER_KEY to any long random string
docker compose up --build
```

Then open the API test pages (Scalar):
- Coordinator: <http://localhost:5200/scalar>
- Gateway: <http://localhost:5100/scalar>

Stop with `docker compose down` (add `-v` to also delete all videos and chunks).

## The live demo (about 3 minutes)

1. `docker compose up --build`
2. Upload a video: in <http://localhost:5200/scalar> use `POST /videos` (a `file` and a `title`), or
   `curl -F "file=@samples/test.mp4" -F "title=Demo" http://localhost:5200/videos`. Poll `GET /videos/{id}` until `"status": "Ready"`.
3. Play the video's `playbackUrl` (looks like `http://localhost:5100/watch/<id>/index.m3u8`) in VLC (*Media → Open Network Stream*),
   in the [hls.js demo](https://hlsjs.video-dev.org/demo/), or in the frontend.
   Open the network tab: the `X-Served-By` response header shows which node delivered each piece.
4. **While it plays**, kill a node: `docker stop node3`. The video keeps playing.
5. Watch the Coordinator react: `docker compose logs -f coordinator`
   → `node-3 is DEAD (last seen 32s ago)` → `repair: 12 chunks short of copies, 12 copied, 0 failed`.
   `GET http://localhost:5200/chunks/stats` shows the redundancy; `GET /nodes` shows who is alive.
6. Bring it back: `docker start node3` → `node-3 is ALIVE again`.

No test video? Make one: `ffmpeg -f lavfi -i testsrc=duration=60:size=1280x720:rate=30 -f lavfi -i sine=frequency=440:duration=60 -c:v libx264 -pix_fmt yuv420p -c:a aac samples/test.mp4`

## Moving the demo to another machine (e.g. a Linux laptop)

*Online:* `git clone`, `cp .env.example .env`, `docker compose up --build` (needs internet for the first build).

*Offline (USB stick):*
```bash
# on the machine that has the images (after `docker compose build`):
docker save -o vidmesh-images.tar vidmesh/coordinator vidmesh/gateway vidmesh/storage-node      # about 265 MB
# copy vidmesh-images.tar + docker-compose.yml + .env (+ samples/test.mp4) to the other machine, then there:
docker load -i vidmesh-images.tar
docker compose up --no-build
```
Both machines must have the same CPU architecture (`uname -m`: x86_64 here). On Fedora, Docker is not installed by default
(Podman is): install Docker Engine, or use `podman compose` and `podman stop node3`. If the browser is on a *different* machine than Docker,
set `PUBLIC_GATEWAY_URL` in `.env` to the Docker machine's address, e.g. `http://192.168.1.50:5100`.

## Working on the code

- .NET 10, ASP.NET Core Minimal APIs. `backend/VidMesh.slnx`; projects in `backend/src/` (`VidMesh.Shared` holds the DTOs, hashing and cluster-key code all services share).
- Run without Docker, one terminal each (from `backend/`):
  ```bash
  dotnet run --project src/VidMesh.Coordinator --urls http://localhost:5200
  dotnet run --project src/VidMesh.Gateway --urls http://localhost:5100 --Gateway:CoordinatorUrl=http://localhost:5200 --Cluster:Key=dev-secret
  dotnet run --project src/VidMesh.StorageNode --urls http://localhost:6001 --Node:Id=node-1 --Node:PublicAddress=http://localhost:6001 --Node:DataPath=./data/node1 --Node:CoordinatorUrl=http://localhost:5200 --Cluster:Key=dev-secret
  ```
  (add `--Cluster:Key=dev-secret` to the Coordinator too, and repeat the node with ports 6002-6004; needs `ffmpeg` on PATH.)
- Internal endpoints require the header `X-Cluster-Key`; the browser never needs it (see `API-FOR-FRONTEND.md`).

### Settings (environment variable form; `__` = nesting)

| Setting | Default | Meaning |
|---|---|---|
| `Cluster__Key` | – (required) | Shared secret of all services |
| `Cors__AllowedOrigins__0` ... | none | Frontend origins allowed by CORS |
| `ConnectionStrings__Coordinator` | `Data Source=./data/coordinator.db` | SQLite file |
| `Coordinator__NodeDeadAfterSeconds` | 30 | Silence before a node counts as dead |
| `Coordinator__ReplicationFactor` | 3 | Target copies of each chunk |
| `Coordinator__MinCopiesForReady` | 2 | A video is Ready only when every segment has at least this many copies |
| `Coordinator__MaxUploadMb` | 500 | Upload size limit |
| `Coordinator__PublicGatewayUrl` | `http://localhost:5100` | Gateway address as the *browser* sees it (used for `playbackUrl`) |
| `Coordinator__RepairIntervalSeconds` / `RepairBatchSize` / `RepairParallelism` | 10 / 50 / 4 | Repair loop |
| `Coordinator__FfmpegPath` / `FfmpegTimeoutMinutes` | `ffmpeg` / 10 | ffmpeg |
| `Gateway__CoordinatorUrl` | `http://localhost:5200` | |
| `Gateway__NodeTimeoutSeconds` / `ChunkCacheMb` | 3 / 200 | Per-node timeout, verified-chunk cache |
| `Node__Id`, `Node__PublicAddress`, `Node__DataPath`, `Node__CoordinatorUrl` | – | Identity and location of a node |
| `Node__HeartbeatSeconds` / `MaxChunkMb` / `MinFreeSpaceMb` / `ScrubIntervalMinutes` | 5 / 20 / 100 / 10 | Heartbeat, chunk size cap, disk reserve, disk scrub (0 = off) |

## How it stays correct

- A chunk's **name is its SHA-256**. Nodes hash what they receive, the Gateway hashes what it fetches, and each node re-hashes its disk periodically.
- A video is **Ready only when every segment has at least 2 stored copies**; its segment list is written once, in one transaction, and never changes.
- **Failover:** the Gateway tries another copy when a node is dead, slow, missing the chunk, or returns corrupt data (and reports bad copies).
- **Repair:** only the Coordinator decides who copies what, so two nodes never repair the same chunk.
- Chunks are written to a temp file and renamed, so a crash can't leave a half-written chunk.

## Known limits

One Coordinator (if it is down, uploads stop; videos already opened keep playing). Built for a closed network: no login, HTTP between
services, a shared secret only. One resolution (no adaptive quality). Extra copies created by repair are not removed when a node returns.
Chunks of failed uploads are left as garbage on nodes.
