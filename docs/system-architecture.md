# System Architecture

`fbmcp-w` is the Layer 2 ingestion and workflow execution agent of `fbmcp-suite`. It sits between raw data sources (files, archives, APIs, databases, and external plugs) and the `fbmcp-c` control plane.

## Position in `fbmcp-suite`

```mermaid
flowchart LR
    subgraph Layer1["Layer 1: Native C++ Engines"]
        fbme["fbme (ZIP/CAB extractor)"]
        fbmp["fbmp (Log/text parser)"]
        fbma["fbma (HTTP API reader)"]
        fbmq["fbmq (DB reader)"]
        fbmdr["fbmdr (Data/rule reporter)"]
    end

    subgraph Layer2["Layer 2: Agent, Plugs & Licensing"]
        plugs["fbmcp-plugs (/opt/fbmcp/plugs)"]
        w["fbmcp-w (fbmcp NativeAOT)"]
        lic["fbmcp-l (.lic & integrity keys)"]
    end

    subgraph Layer3["Layer 3: Control Plane & Storage"]
        c["fbmcp-c (:5080)"]
        pg["PostgreSQL 17 (fbmcpc)"]
        sandbox["Embedded fbmcp-w (/app/fbmcp-w/fbmcp)"]
    end

    subgraph Layer4["Layer 4: AI & MCP"]
        wmcp["fbmcp-w-mcp"]
    end

    fbme --> w
    fbmp --> w
    fbma --> w
    fbmq --> w
    fbmdr --> w
    plugs --> w
    lic -.-> w
    lic -.-> Layer1
    w -- "HTTPS or loopback (FBMCP_API_TOKEN)" --> c
    c --> pg
    c -- "spawns per sandbox request" --> sandbox
    wmcp -- "wraps CLI" --> w
```

## Relationships with Other Repositories

### Layer 1 Native C++ Engines (`fbme`, `fbmp`, `fbma`, `fbmq`, `fbmdr`)

`fbmcp-w` consumes all five C++ engines:
- **Build time**: `scripts/build-native.sh` compiles all five libraries from sibling checkouts (`FBMCP_SRC`, pinned in `.github/dependencies.env` at `v4.1.0`) into `native/<rid>/`, generates `abi.json` and `versions.json`, and builds the test parser plugin. `Fbmcp.Native.csproj` references each engine's C# binding project directly (`<FbmcpSrc>/<lib>/bindings/csharp/...`) and embeds `versions.json`.
- **Runtime**: `fbme`, `fbmp`, and `fbmdr` are loaded at startup. `fbma` and `fbmq` are loaded on demand when a workflow configures an `api` or `db` source. Each library is checked against its expected build version and verified via its native `*_attest` symbol bound to the compiled-in public keys from `<lib>/src/license/pubkeys.generated.h`.

### `fbmcp-plugs`

`fbmcp-plugs` provides standalone NativeAOT connector executables (`AbuDhabiAdrec`, `AgencyListings`, `DubaiDld`, built on `Fbmcp.Plugs.Sdk`). In the container image, they are published into `/opt/fbmcp/plugs` and registered in `fbmcp.json` under `runtime.plugs` (configured via `FBMCP_PLUGS`). `fbmcp-w` invokes them as isolated child processes over the protocol v1 stdin/stdout JSON contract and parses their output CSV files with `fbmp`.

### `fbmcp-c` (Control Plane)

`fbmcp-w` interacts with `fbmcp-c` over outbound HTTP(S) only, authenticated with `remote.auth.token` (typically `${env:FBMCP_API_TOKEN}`) as a Bearer token or API key header:
- **Agent lifecycle & work**: `POST /agents/{id}/register`, `GET /agents/{id}/workflows`, `GET /agents/{id}/work?wait=30&configs=<state>`, `POST /work/{id}/claim`, `POST /work/{id}/lease`, `POST /runs/{id}/events`.
- **Config sync (pull-only)**: `GET /workflows/{id}/config` and `GET /workflows/{id}/config/{revision}`. Workflow definitions are authored in the portal and stored in `fbmcp-c`; `fbmcp-w` never pushes configs back.
- **Data ingestion**:
  - `POST /ingest/segments` (`application/vnd.fbmcp.segments`, `FBS1` envelope with zstd-compressed `FC2` columnar segments and CRC32C) for match rows and rule rows. `fbmcp-c` accepts bodies up to 32 MB.
  - `POST /ingest/measures` for streaming dataset measure aggregations and value sketches.
  - `POST /ingest/runs` for finished run summaries and stats.
- **Source coordination**: `POST /workflows/{id}/source/lease`, `DELETE /workflows/{id}/source/lease`, and `PUT /workflows/{id}/source/cursor` so multiple agents do not read the same API/DB/plug cursor concurrently.
- **Audit shipping**: `POST /audit/batches` to ship signed audit entries off the worker machine.
- **Embedded workflow sandbox**: The `fbmcp-c` container image embeds the `fbmcp-w` binary at `/app/fbmcp-w/fbmcp`. When an operator tests a workflow in the portal (`daph`), `fbmcp-c` spawns `fbmcp sandbox --dir <tmp> --input <file>` with the workflow JSON on stdin and returns the JSON result from stdout.

### `fbmcp-l` (Licensing & Integrity)

`fbmcp-l` issues the offline `FBM1` Ed25519 `.lic` files verified by `fbmcp-w` (`fbmcp-w.lic`) and by each native engine (`fbme.lic`, `fbmp.lic`, `fbma.lic`, `fbmq.lic`, `fbmdr.lic`), and generates the public key headers (`PubKeys.Generated.cs` and `pubkeys.generated.h`) compiled into `fbmcp-w`.

### `fbmcp-w-mcp` (in `fbmcp-ai`)

`fbmcp-ai/mcp/fbmcp-w-mcp` wraps the local `fbmcp` CLI to expose workflow validation, execution, and inspection tools over MCP.

### `fbmcp-docker` (Deployment & Network Topology)

`fbmcp-docker/fbmcp-w/Dockerfile` packages the NativeAOT `fbmcp` binary, its native libraries, and `/opt/fbmcp/plugs`.
In `docker-compose.yml`:
- `fbmcp-w` runs with `network_mode: "service:fbmcp-c"`, sharing the loopback interface of `fbmcp-c`.
- This allows `fbmcp-w` to post to `http://127.0.0.1:5080` over loopback, satisfying `fbmcp-w`'s transport security rule (plain HTTP is allowed only on loopback; remote hosts require HTTPS with TLS certificate verification).
- For distributed deployments outside the `fbmcp-c` host, `fbmcp-w` connects to `fbmcp-c` over HTTPS through Caddy (`proxy`) using `FBMCP_API_URL` and `FBMCP_API_TOKEN`.
