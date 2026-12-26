# AGENTS.md

Guidance for coding agents working in this repository.

## Product

Anime Tracker pulls the seasonal anime listing from AniList into MongoDB and answers one question
per show: **when will every episode be out?** Every card carries that countdown, so a season can be
triaged into "watch now", "wait N weeks", and "no end announced" — and sorting by soonest bingeable
is one click away. Both views open on the **highest-rated** shows first, because a season nobody has
heard of is triaged by reputation before it is triaged by date. Score, vote count, popularity,
format and genres exist to pick between shows, never to replace the countdown.

A second question hangs off the first: **is it out in French?** A `French dub` filter and a badge
answer it from streaming platforms — Crunchyroll and ADN — never from AniList, which publishes nothing
about dubs. See [ADR 0003](docs/adr/0003-vf-from-platforms-through-vpn-egress.md) and
[the plan](docs/plans/french-dub-filter.md). A click on an anime opens its destinations: AniList, the
platform series the dub sync checked, and AniList's other streaming links.

A third one leaves the season altogether: **what else did this studio make?** From any anime, `More from
<studio>` opens the studio's filmography — every work it was the main studio of, newest first, as posters
by year or as a list. A work there carries no countdown; its season label is the way to the season that does.

There is no user state — no watchlist, no per-episode progress. Browsing is anonymous; the privileged
actions are triggering a refresh and correcting a French dub match.

Product text is English. These documents are French.

See [CONTEXT.md](CONTEXT.md) for the domain vocabulary.

## Repository map

```text
back/
  AnimeTracker.Abstractions/       Models, transports, ports. Depends on nothing.
  AnimeTracker.Core/               AnimeService, StudioService, BingePredictor, AnimeRefreshJob, assemblers;
                                   Services/Dub: DubService, the sync job, titles, alignment, coverage.
  AnimeTracker.Adapters.AniList/   Only project that knows AniList's GraphQL schema.
  AnimeTracker.Adapters.Crunchyroll/  French dub: Crunchyroll's website API, through the egress proxy.
  AnimeTracker.Adapters.Adn/       French dub: ADN's public gateway, through the egress proxy.
  AnimeTracker.Adapters.MongoDB/   Repositories, BSON conventions.
  AnimeTracker.Adapters.Hangfire/  Recurring-job scheduling, Mongo storage.
  AnimeTracker.Web/                API, auth, composition root, static SPA hosting.
  AnimeTracker.AppHost/            Aspire: MongoDB, Keycloak, API, Vite.
  AnimeTracker.Integration.Tests/  Two instances against a real MongoDB (Testcontainers), one of them killed.
front/
  src/config/    Runtime config, theme, view-mode preference
  src/core/api/  Axios client, TanStack Query hooks, hand-written API types
  src/core/      binge.ts — countdown formatting and filtering; ranking.ts — sort, thresholds,
                 format and adult filters; refreshRuns.ts — run labels and duration; dub.ts —
                 French dub filter, badge and case labels; destinations.ts — where a click leads;
                 routes.ts — the addresses; filters.ts — the season toolbar's state; studio.ts — a
                 filmography's years, formats and dates
  src/view/      router.tsx, the layout, the refresh-runs and dub-matches drawers, the two season
                 views, and studio/ — the filmography
deploy/build/    Single-container image and deployment script
```

Backend: .NET 11 (SDK pinned to 11.0.100 in `global.json`), ASP.NET Core, Aspire 13.6, MongoDB, Hangfire,
xUnit v3 on Microsoft.Testing.Platform.
Frontend: React 19, TypeScript 7, Vite+ (Oxlint, Oxfmt, Vitest via `vite-plus/test`), MUI 9, TanStack Query,
Axios, `react-oidc-context`, React Router 8 (data router, `createBrowserRouter`). Node 26, pnpm 12. Lint and format settings come from
`@elyspio/vite-eslint-config` (`getDefaultConfig` in `front/vite.config.ts`).

## Invariants

These are the properties the design rests on. Changing them is a product decision, not a refactor.

### The prediction

- `BingePredictor` is pure and static, and its result is **computed on every read, never stored**.
  It is a function of the episode list plus today's date; a stored copy would be stale the next
  morning and wrong again after any change to the algorithm.
- When the schedule reaches the last announced episode, that date is **`Announced`** — the
  broadcaster's, not ours. The distinction between a measurement and a guess is one the product has
  always claimed on screen and could not make until the source began publishing future dates; do not
  collapse `Announced` back into `Estimated`.
- The cadence is the **median** interval between **distinct** release dates, and now only fills in
  the tail a schedule does not cover. Median absorbs a pause week that a mean would smear across the
  whole estimate; distinct dates stop a double episode from registering as a zero-day gap.
- An anime whose total episode count was never announced gets `UnknownEnd` and **no date**, and so
  does one with a total but no published slot at all. Inventing a plausible 12-episode default would
  make the countdown untrustworthy everywhere, because nothing on screen would distinguish a
  measurement from a guess.
- Only episodes whose release date has passed count as released. The stored list mixes aired and
  scheduled episodes.
- Success green is reserved for "bingeable" in the UI. Nothing else may use it.

### The source

- Anime data comes from **AniList's public GraphQL API** (`AniList:Endpoint`). No credentials, no
  solver, no browser: a season is one paginated query that returns everything — scores, vote
  histogram, popularity, studios, genres, format, adult flag and the **airing schedule, future
  dates included**. See [ADR 0002](docs/adr/0002-anilist-replaces-nautiljon.md) for why the previous
  source was abandoned rather than worked around.
- **Page on `hasNextPage` and nothing else.** `pageInfo.total` is capped at 5000 for every query, so
  treating it as a count pages far past the end of a season. `AniList:MaxPages` only guards against
  a source that never says it has finished.
- Episodes are dated by their **Japanese broadcast day**, not by UTC. AniList publishes each slot as
  a Unix timestamp and late-night slots — 01:30 on a Saturday is an entire genre's habit — fall on
  the previous day when read as UTC. JST has no daylight saving, so the offset is a constant.
- An anime's identity is its **AniList id**, never its title or URL.
- A refresh is one fetch and lands in about a second. It still goes through the queue:
  `POST /api/animes/refresh` answers 202, which is what gives the button and the nightly job a single
  path and leaves a written record of every run. A season already refreshing comes back as **409**
  carrying that run.
- **A run whose instance died is resumed, under the same run**, by another instance: Hangfire hands it the
  job. That is not a retry, a run that failed stays failed. `Interrupted` is for the run whose job is gone.
- **A run belongs to one job**, the first to begin it (`RefreshRun.JobId`). A run found without a job is
  queued again under the same id, so two jobs can exist for it: the one refused by `Begin` does nothing.
- **No automatic retry.** `GlobalJobFilters` sets `AutomaticRetry` to zero attempts. A refresh is
  idempotent and cheap to trigger again by hand; ten silent replays of a failing job are not
  something anyone asked for.
- **AniList stays credential-free and solver-free**, and is always called directly. The French dub
  platforms are the only other sources ([ADR 0003](docs/adr/0003-vf-from-platforms-through-vpn-egress.md)).
- The AniList client carries **no resilience pipeline**, and `AddHostingDefaults` deliberately does
  not put one on every client. The API allows 30 requests a minute and a season costs two; the only
  failure worth special handling is a 429, whose `Retry-After` the client obeys literally.
- GraphQL reports failure **inside a 200**. Reading only the status code would store an empty season
  and call it a success — `AniListClient` inspects the `errors` array.
- `AnimeRepository.Refresh` replaces a season wholesale. One fetch carries every field an anime has,
  so there is nothing stored worth merging in; only the document id survives.
- Tests never reach the network beyond a local container. Drive the adapter through `FakeHttpMessageHandler`.

### French dub

- **A dub is measured, never predicted.** The stored fact (`DubMatch`) is which AniList episode
  numbers a platform has, and which of them in French. `Up to date` and `Complete` are computed on
  every read by `DubCoverage`, like `BingePredictor`, and compare **sets of episode numbers**, never
  counts: French audio on episodes 1, 2 and 4 is not "3 of 3".
- **`Up to date`** needs at least one episode released in Japan, and every released number in French
  on a single platform. **`Complete`** needs a known announced total — the data, not the `UnknownEnd`
  status — and every number from 1 to N on a single platform. No union across platforms.
- **Unknown is not absent.** An anime never matched has no `dubs` at all: no badge, excluded from both
  filters. A challenge, a refusal, an outage or an unreachable proxy stop the platform for the run and
  keep every stored measurement (`DubPlatformUnavailableException`); they are never read as "no dub".
- **A wrong match is worse than a missing one**, for the reason ADR 0002 gives. A series is kept only
  when a lenient title match (`DubTitles`) **and** the date agree: one of its seasons must have an
  episode released within three days of the anime's first episode (`DubAligner`). That episode also
  fixes the numbering, which handles seasons numbered on (13, 14…) and grouped seasons. Two seasons on
  the date, or two episodes on one number, end as unaligned. Matches made on the title alone are listed
  for review in the dub-matches drawer.
- **Platforms are only ever reached through `Dub:Proxy`**, the egress proxy in the qBittorrent pod.
  Its only purpose is to keep the platforms from ever seeing — and banning — the local network's
  address; the exit country does not matter and is not modelled. Without `Dub:Proxy` an adapter is not
  registered at all: there is no fallback to the local address.
- **Crunchyroll is behind Cloudflare, which judges the client's TLS handshake.** .NET's is challenged
  every time on Windows, and on Linux as soon as a session is resumed. So Crunchyroll is reached through
  `Crunchyroll:Gateway`: an nginx beside the egress proxy that the client talks plain HTTP to, and that
  opens the TLS connection itself (no session reuse) from the VPN exit. That works from any OS. Without a
  gateway the client falls back to `Dub:Proxy` with TLS resumption off, HTTP/1.1 and a browser user
  agent — which passes on Linux only.
- **The dub sync is its own run**, of type `Dub`, queued by every successful AniList refresh — there is
  no separate trigger. One active dub run per season; a refresh stays possible while it goes. It prunes
  the matches of animes no longer in the season from a fresh read at the end, not from the list it
  started with.
- **Dub data lives in its own collections**, `DubMatch` and `DubOverride`, keyed `(AniList id,
  platform)` with a unique index, because `AnimeRepository.Refresh` replaces a season wholesale. An
  override (`Pinned`, `Blocked`) is never touched by a sync, and a pin is checked against the
  platform's own series pages.
- **The badge is ink, never green**, and reads `FR dub 8/12 · Crunchyroll`.

### Studio filmography

- A studio's identity is its **AniList id**, stored beside the name of an anime's first main studio
  (`StudioId`). Never its name. An anime stored before the field existed has none, and **does not
  need its season refreshed to get one**: its link goes through `GET /api/animes/{sourceId}/studio`,
  which asks AniList for that one anime's main studio (one small request), writes the id on the stored
  anime, and answers with the filmography. The first main studio, as on a season refresh — the two
  paths must name the same studio for the same anime.
- A filmography is **fetched the first time it is read, then never again on its own**. It lives in its
  own collection, `StudioFilmography`, keyed by studio id with a unique index. The only thing that
  replaces it is `POST /api/studios/{id}/refresh` — admin-only, and **synchronous**: it is the same few
  requests the first read already makes inline, and nothing follows from it, so it leaves no run.
- **Only a studio some stored anime credits is ever asked of AniList** (or one already fetched), and
  only a **stored anime** is ever asked its studio. Both reads are anonymous; without that guard, walking the ids would spend the 30 requests a minute the nightly
  refresh shares. `StudioService` also lets **one fetch per studio** run at a time.
- A filmography costs **one request per fifty works**, and uses its own, lighter query: no airing
  schedule, so **no countdown**. A work is not an anime of a season, and is never run through
  `BingePredictor`.
- An unknown studio is the one failure AniList does **not** report inside a 200: the whole reply is a
  **404**. The adapter reads it as "no such studio"; every other failure surfaces as a 502 carrying the
  message.
- **What is shown and in what order is decided on every read** (`StudioAssembler`), not when storing:
  music videos are left out, and the order is newest first with **the undated works ahead** — and, for
  the same reason, a missing month or day ahead of every known one in its year. A start date keeps only
  the parts AniList published: "2027" is not the 1st of January.
- A work's season is AniList's own when it names one, else the one its start month falls in, else none.

### Routing

- Three addresses: `/` is **the current season, whichever it is**; `/2026/fall` is that season;
  `/studios/{id}` is a filmography. `/animes/{sourceId}/studio` is only a way in: it names the studio
  and replaces itself with the studio's address. Anything else goes to `/`. The API's SPA fallback serves all of them.
- `/login/callback` is a route that renders the current season and **must not redirect**: the one-time
  code is still in the query string when it mounts. The sign-in restores the real path through the
  router (`onSignedIn`), never by rewriting `window.history` behind its back.
- The season toolbar's state lives in the layout (`SeasonFilters`), above the pages, so a detour through
  a studio does not reset it.

### Scheduling and storage

- Development runs MongoDB as a **one-member replica set**, built from
  `AnimeTracker.AppHost/mongo/Dockerfile`, so change streams and transactions behave as they do in
  a real deployment. The image bakes the internal-auth keyfile mongod demands of any replica set
  running with authentication, and the entrypoint initiates the set once the server is up — the
  stock entrypoint strips `--replSet` for its own bootstrap, so it cannot do this itself.
- Development credentials are fixed at `aspire`/`aspire` and committed on purpose. That is a
  loopback container holding a public broadcast schedule; deployments supply their own connection
  string and never read these.
- The Mongo host port is pinned to 27017 because the set advertises itself as `localhost:27017`.
  On a random host port the driver would discover that address and dial a port nothing serves.
- `IDistributedLock` (`MongoDistributedLock`, collection `locks`) is what replaces a `SemaphoreSlim` as
  soon as two instances matter: queuing a run, fetching a studio, and the pace of each dub platform. It
  expires 30 seconds after its holder died.
- Both MongoDB clients (the application's and Hangfire's) set a **10 second socket timeout**, unless the
  connection string has its own. Without it, when an instance and the MongoDB primary vanish together,
  the survivor waits on dead connections and never takes the jobs over.
- **A stop has to fit in the 30 seconds Kubernetes gives**: 5 for the requests still going, 5 for the
  jobs, 13 at worst for the telemetry to flush. AniList's rate limit alone would hold it for minutes.
- Hangfire nonetheless uses `CheckQueuedJobsStrategy.TailNotificationsCollection` rather than its
  default change-stream watcher. Both are instant; this one costs the app no dependency on the
  deployment's topology, so pointing it at a standalone MongoDB stays a supported configuration.
- `MongoMappings.Register()` owns every process-wide BSON convention, and runs before any collection
  is resolved. Enums are stored **as names**, so reordering one cannot reinterpret stored documents.
  Guids get an **explicit `Standard` representation**: driver 3.x has no default and throws rather
  than guessing, because the legacy layouts byte-order the value differently and picking wrong is
  silent corruption. Never put a BSON attribute on a `Models/Base` type to work around this — those
  types are shared with the transports.

### Layering

- Controllers talk to services only (`IAnimeService`). A controller never injects a repository or
  an adapter.
- Transports live in `Abstractions/Models/Transports`, entities in `Models/Entities`, base models
  in `Models/Base`. Interfaces live in `Abstractions/Interfaces`, implementations in Core.
- One `Add*` extension per project, wired in `Web/Program.cs` and nowhere else.

### Tracing

- Every behavioural class (controller, service, adapter, repository) takes its `ILogger<T>` and every
  public method opens `using var trace = logger.Trace($"{Log.F(arg)}")` (`Elyspio.Utils.Telemetry`).
  Private helpers and pure mappings do not. Static classes (`BingePredictor`, `AnimeAssembler`) and
  the hosted service are exempt — they hold no behaviour worth a span.
- Telemetry is bootstrapped in `Web/Program.cs` by `builder.AddElyspioTelemetry(...)` and configured
  only by the standard `OTEL_*` variables (Aspire locally, the chart in the cluster). There is no
  ServiceDefaults project; health checks, service discovery and HTTP resilience live in
  `Web/Hosting/HostingModule.cs`.

### Auth

- `GET /api/animes` and `GET /api/animes/refreshes` are `[AllowAnonymous]`: the data is a public
  broadcast schedule, and whether a refresh has ever succeeded explains an empty grid to whoever is
  looking at one. Everything that mutates carries `[Authorize(AuthModule.AdminPolicy)]`. There is
  **no default policy** — unlike the reference application, adding an endpoint leaves it anonymous,
  so new mutating routes must opt in explicitly.
- A refresh run is served anonymously, so its `Error` carries `exception.Message` and never a stack
  trace. A dub run is no different.
- `GET /api/studios/{id}` and `GET /api/animes/{sourceId}/studio` are `[AllowAnonymous]` and may reach
  AniList on their first read, which is why both are guarded by the stored animes. `POST /api/studios/{id}/refresh` carries the admin policy.
- `PUT /api/dubs/{sourceId}/{platform}`, the override of a French dub match, carries
  `[Authorize(AuthModule.AdminPolicy)]` like the refresh. `GET /api/dubs/cases` is public: which series
  an anime was matched to is a fact about a public schedule.
- Keycloak nests roles under `realm_access.roles` **and** `resource_access.[client].roles`, and a token
  only ever carries a given role in one of the two — the local realm grants `anime-tracker-admin` as a
  realm role, the deployed `apps` realm grants it as a client role on `a-anime-tracker`. `AuthModule`
  flattens both into role claims; the client branch is scoped to `Auth:Audience`, so roles the token
  carries for other clients stay invisible here.
- The frontend does not decode the token to decide what to render. It calls the API and renders the
  refusal, so the required role has a single definition.
- The Hangfire dashboard is browser-navigated and a bearer token cannot reach it. It is mapped in
  Development only. Exposing it in production requires a cookie/OIDC scheme, not an exception.

## Development

```bash
aspire run                                  # Mongo + Keycloak + API + Vite
dotnet build back/AnimeTracker.slnx
dotnet test --solution back/AnimeTracker.slnx
```

### When the build cannot write its output

A running AppHost holds `AnimeTracker.Web`'s assemblies open, so `dotnet build` fails with
`MSB3021 … being used by another process` — no compile error, just a locked file. **Stop the
AppHost and start it again rather than working around it**: building into a scratch directory
proves the code compiles but leaves the running app on the old binaries, which is how a fix gets
declared done while the process under test never received it.

```bash
aspire ps                                   # which AppHosts are running
aspire stop                                 # this one; --all for every AppHost
aspire run
```

Restarting is also the only way a backend change reaches the running app: the API is not
hot-reloaded. `aspire start` runs the same thing detached, and `aspire logs` reads a resource's
output without attaching to it.

```bash
cd front
pnpm install --frozen-lockfile
pnpm check    # vp check: Oxfmt + Oxlint (type-aware) + TypeScript; read-only
pnpm fmt      # vp fmt rewrites files; review the diff
pnpm test
pnpm build
```

Seed accounts in the local realm: `admin`/`admin` holds `anime-tracker-admin`; `user`/`user` holds
nothing, which is how the 403 path stays exercised.

**First run starts with an empty database.** The grid renders its empty state until someone signs in
as `admin` and triggers a refresh — that button is the bootstrap path.

## Testing expectations

- **Assertions use Shouldly, doubles use NSubstitute.** No `Assert.*`, no hand-rolled stubs for
  interfaces — `FakeHttpMessageHandler` stays because `HttpMessageHandler.SendAsync` is protected
  and cannot be substituted.
- Prediction or cadence changes: extend `AnimeTracker.Core.Tests`. Refresh choreography — who is
  asked, in what order, what the run ends up saying — lives in `AnimeServiceTests`, every port
  substituted.
- Anything stored: extend `MongoMappingsTests`. It round-trips the entities through BSON with no
  server, and it is the layer that had no test until a run failed to insert in production.
- AniList mapping changes: extend `AnimeTracker.Adapters.Tests`. Two layers matter and both must
  stay: `MediaAssemblerTests` pins the mapping *rules* over hand-written nodes, and the recorded
  replies under `Fixtures/` pin the API's *shape* — they are the only thing that catches a schema
  change upstream. Re-record a fixture by replaying the adapter's own query, never by editing it.
- A fixture cannot express a field AniList has never returned, so the rules layer is where nulls,
  unknown formats and empty nodes are covered. Every one of them appears in a real season.
- The studio query follows the same two layers: `Fixtures/studio-6309-page*.json` are Studio Bind's
  filmography recorded five works a page, `MediaAssemblerTests` covers the dates and seasons no fixture
  holds. `StudioServiceTests` is the choreography — when the store answers, when the source is asked,
  what a refusal looks like — and the ordering rule.
- French dub follows the same two layers. The replies under `Fixtures/crunchyroll` and `Fixtures/adn`
  pin each platform's *shape*, and are re-recorded with the `record.sh` beside them — through the
  egress proxy, with curl, which Cloudflare lets through. Hand-written nodes pin the
  *rules*: `DubTitlesTests`, `DubAlignerTests` and `DubCoverageTests` in Core, the refusal and
  malformed-reply cases in the adapter tests. The sync's choreography — which series is tried, in what
  order, what is saved, what the run says — lives in `DubServiceTests`, every port substituted.
- Anything two instances share: extend `AnimeTracker.Integration.Tests`. It needs Docker, takes about a minute
  and a half, and starts the real application as two processes to kill one. The sources stay local fakes.
- Countdown formatting or filtering changes: extend `front/src/core/binge.test.ts`. Sort or
  threshold changes: `ranking.test.ts`. Run progress or duration: `refreshRuns.test.ts`. French dub
  filter and badge: `dub.test.ts`; where a click leads: `destinations.test.ts`. Addresses:
  `routes.test.ts`; the toolbar's active count: `filters.test.ts`; a filmography's grouping, formats and
  dates: `studio.test.ts`.
- The `AnimeSeason`, `BingeStatus`, `RefreshStatus`, `RefreshKind` and dub enum names are a contract between
  `JsonStringEnumConverter` and the hand-written TypeScript unions in
  `front/src/core/api/types.ts`. Both halves of the tripwire exist and must be edited together:
  `EnumContractTests` in `AnimeTracker.Core.Tests`, and `types.test.ts` on the frontend, where each
  union is declared once as a `Record<Union, true>` so the compiler catches a forgotten member.
- The **vote count** (`VotesCount`, the sum of AniList's score histogram) and **popularity**
  (members who listed the show, graded or not) are different numbers. Only the first says how many
  people graded the show. Do not use one where the other is meant.

## Code style

- `.editorconfig` is authoritative: UTF-8, LF, final newline, tabs at width 4. YAML, Markdown and
  JSON use spaces.
- C# has nullable reference types and implicit usings enabled. Follow the existing file-scoped
  namespaces, primary constructors, records, and cancellation-token propagation.
- MUI 9 removed system props: layout goes in `sx`, not as direct props on `Stack`/`Typography`.
- This project's namespace ends in `.MongoDB`, which shadows the driver's `MongoDB.*` namespaces.
  Import the nested namespace rather than writing a fully qualified type.
- Comments explain concurrency, source quirks or design constraints — not what the code says.
- Product UI text is English; these documents are French; code, identifiers and comments are English.

## Deployment cautions

`deploy/build/build.ps1` builds the single-container image, pushes it to an external registry
**and deploys it**: it ends by calling the chart's `deploy.ps1` with the new tag as `-Tag`. The chart
lives in the infrastructure repository, at `infrastructure-elylan/kubernetes/apps/anime-tracker`,
whose local clone is `P:\own\common\keycloak`. Run it as the last step of the delivery workflow
below, or when explicitly asked to publish — never on its own initiative otherwise.

### Delivery workflow

Every change the owner asks for ships the same way, and production is where it gets accepted:

1. A new branch off an up-to-date `main` (`feat/…`, `fix/…`, `docs/…`), never a commit on `main`.
2. Checks green before anything leaves the machine: `dotnet test --solution back/AnimeTracker.slnx`
   when the backend moved, `pnpm check` and `pnpm test` in `front/` when the frontend did.
3. Push, and open the PR against `main` (title and body in French).
4. **Deploy that branch to production** with `deploy/build/build.ps1`, from the branch's working
   tree — the image is built from what is checked out, so the branch is what goes live.
5. **Leave the PR open.** The owner tests in production and merges it themselves; an agent never
   merges it, nor deletes the branch. Say in the hand-off which image tag went out.

Production can therefore run a branch that `main` does not hold yet. Until that PR is merged, the
next branch starts from `main` and its deployment would roll the open one back: say so before
deploying over an unmerged PR.

The app runs with **several replicas**, without session affinity, and can be rolled. Every instance has a
Hangfire server and registers the daily job; none removes it on stopping. A stopped instance gives its dub
sync back within seconds; one that vanishes has its job taken over within 45 seconds (30 for
`SlidingInvisibilityTimeout`, 15 for the queue poll). `CloseAbandonedRuns` closes only the runs whose
job Hangfire no longer holds. Nothing in memory may be needed by the other instance: use the store.

Versions before this rule **deleted the daily job on stopping and closed every running run on starting**:
stop them completely before starting this one, and the reverse for a rollback. The same goes for an upgrade
of Hangfire.Mongo that migrates its schema, and for a change to the parameters of a job's method: keep the
old overload until the jobs stored with it are gone.

The French dub egress proxy lives in the infrastructure repository, as a container of the qBittorrent
pod (`kubernetes/apps/torrent`, `dubEgress` in its values): a tinyproxy limited to the platforms'
domains, reached in the cluster at `dub-proxy.apps.svc.cluster.local:8888` and from the LAN at
`10.0.1.123:8888`, and the Crunchyroll gateway (nginx) on port 8889 of the same Service. The application
gets them through `Dub:Proxy` and `Crunchyroll:Gateway`. This repository never holds a
NordVPN credential.

The deployed app is reachable at `https://binge.animes.elyspio.fr`, validates tokens against the
`apps` realm on `auth.elyspio.fr`, and stores everything in one MongoDB database — Hangfire's
collections included. The grid only needs an outbound HTTPS call to AniList at runtime. The dub sync
also depends on the egress proxy and, through it, on the streaming platforms; none of that is on the
path of an AniList refresh or of a page load.
