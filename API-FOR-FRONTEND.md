# VidMesh API for the frontend

Everything you need to build the UI. Start the backend with `docker compose up --build` (see `README.md`); interactive docs:
<http://localhost:5200/scalar> (Coordinator) and <http://localhost:5100/scalar> (Gateway).

**Two services are called from the browser:**

| Base URL | Used for |
|---|---|
| `http://localhost:5200` (Coordinator) | upload, list videos, video status, cluster info |
| `http://localhost:5100` (Gateway) | playback (the `playbackUrl` you are given) |

CORS is enabled for `http://localhost:5173` (Vite) and `http://localhost:3000`. For another origin set `FRONTEND_ORIGIN` in `.env`.
**Never** call the storage nodes (ports 6001-6004) or send the `X-Cluster-Key` header: those are internal.

## Calls

| What the UI needs | Request | Result |
|---|---|---|
| **Upload** | `POST http://localhost:5200/videos` as `multipart/form-data` with fields `file` and `title` | `202 { "videoId": "...", "status": "Processing" }` |
| **List videos** | `GET http://localhost:5200/videos` | `VideoDto[]`, newest first |
| **One video / progress** | `GET http://localhost:5200/videos/{id}` | `VideoDto`. Poll every ~2 s while `status` is `"Processing"` |
| **Play** | give `playbackUrl` from the `VideoDto` to hls.js | see below |
| **Cluster health** (optional page) | `GET http://localhost:5200/nodes` | `NodeStatusDto[]` |
| **Redundancy** (optional) | `GET http://localhost:5200/chunks/stats` | `ChunkStatsDto` |

### `VideoDto`
```json
{
  "videoId": "01a25943001f7196869854c4595d5bed",
  "title": "Lecture 1",
  "status": "Ready",
  "segmentCount": 15,
  "durationSeconds": 60,
  "createdAt": "2026-12-09T03:28:02.2278435Z",
  "error": null,
  "playbackUrl": "http://localhost:5100/watch/01a25943001f7196869854c4595d5bed/index.m3u8"
}
```
- `status` is exactly one of `"Processing"`, `"Ready"`, `"Failed"` (strings).
- `playbackUrl` is `null` unless the video is `Ready`. `error` is `null` unless `Failed` (then it is a readable reason).
- `segmentCount` and `durationSeconds` are `0` until `Ready`. Dates are ISO-8601 UTC.

### `NodeStatusDto` (for a cluster page)
```json
{ "nodeId": "node-1", "address": "http://node1:6001", "isAlive": true, "lastSeen": "2026-12-09T03:28:02Z", "freeSpaceMb": 25000, "chunkCount": 11 }
```
A node shows `isAlive: false` about 30 s after it stops (try `docker stop node3`).

### `ChunkStatsDto`
```json
{ "chunksInUse": 15, "fullyReplicated": 15, "underReplicated": 0, "withoutLiveCopy": 0, "replicationFactor": 3, "liveNodes": 4 }
```

## Errors
Every 4xx/5xx has the same body: `{ "error": "readable message" }`.

| Status | Meaning |
|---|---|
| 400 | bad input (missing title/file, not a video, title over 200 characters) |
| 404 | unknown video or route |
| 413 | upload too large (limit 500 MB) |
| 415 | upload was not `multipart/form-data` |
| 503 | not enough storage nodes alive to accept an upload (need 2), or Coordinator unreachable from the Gateway |

## Upload with progress (plain JavaScript)
`fetch` can't report upload progress; use `XMLHttpRequest` (or axios, which wraps it):
```js
function upload(file, title, onProgress) {
  return new Promise((resolve, reject) => {
    const form = new FormData();
    form.append('file', file);
    form.append('title', title);
    const xhr = new XMLHttpRequest();
    xhr.open('POST', 'http://localhost:5200/videos');
    xhr.upload.onprogress = e => e.lengthComputable && onProgress(e.loaded / e.total);
    xhr.onload = () => xhr.status === 202 ? resolve(JSON.parse(xhr.responseText))
                                          : reject(JSON.parse(xhr.responseText || '{"error":"upload failed"}'));
    xhr.onerror = () => reject({ error: 'network error' });
    xhr.send(form);
  });
}
```
After `202`, poll `GET /videos/{videoId}` every 2 s until `status !== "Processing"` (processing a 1 minute video takes a few seconds; longer videos take longer).

## Play with hls.js
Only Safari plays HLS natively, so use [hls.js](https://github.com/video-dev/hls.js):
```js
import Hls from 'hls.js';
const video = document.querySelector('video');
if (Hls.isSupported()) {
  const hls = new Hls();
  hls.loadSource(videoDto.playbackUrl);
  hls.attachMedia(video);
} else if (video.canPlayType('application/vnd.apple.mpegurl')) {
  video.src = videoDto.playbackUrl;       // Safari
}
```
Optional, for a demo: every chunk response has an `X-Served-By` header (`node-1`..`node-4`, or `cache`) saying which node delivered it.
It is readable from JavaScript (e.g. in an hls.js `xhrSetup`/loader hook) and visible in the browser's network tab.

## Handy for development
- A test video: `ffmpeg -f lavfi -i testsrc=duration=60:size=1280x720:rate=30 -f lavfi -i sine=frequency=440:duration=60 -c:v libx264 -pix_fmt yuv420p -c:a aac test.mp4`
- Show the "kill a node" moment in the UI by polling `GET /nodes` and `GET /chunks/stats` every 2 s while running `docker stop node3`.
