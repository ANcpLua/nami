# The hosted copy on Fly.io

Status: prepared on 2026-12-23, not deployed. For whoever puts the [hosted mode](specs/hosted.md) online at `nami.otel.cc`, keeps it
running or switches it off. [`fly.toml`](../fly.toml) is its whole configuration; the reasons and the steps are here. A copy of your own needs none
of this: [deploy-railway.md](deploy-railway.md), or any other container host.

Agreed on 2026-12-23: at most 5 USD a month, for ten days at first.

## What runs

One machine with one volume in Frankfurt, from the image that `main` publishes (`ghcr.io/ancplua/nami`).

| In `fly.toml` | Why |
| --- | --- |
| `shared-cpu-1x` with 512 MB, `swap_size_mb = 512`, `DOTNET_GCHeapHardLimit` of 160 MiB | The smallest that held ([the size](#the-size)) |
| `primary_region = "fra"` | The directory's description says that telemetry is stored in the EU |
| Volume `nami_data`, 3 GB at `/data`, `scheduled_snapshots = false` | The store and the sign-ins. Fly.io takes a snapshot of every volume once a day unless it is told not to, and the privacy page says that there is no backup |
| Nothing about a user | Fly.io gives the folder of a volume to the user of the image, so nami writes there as `app` and needs no root |
| `kill_signal = "SIGTERM"`, `kill_timeout = 60` | Without them it is SIGINT and 5 seconds; nami takes up to 8 (`NAMI_STOP_BUDGET_SECONDS`) to answer what it has begun and to close its store |
| `auto_stop_machines = "off"`, `auto_start_machines = false` | The [sample project](specs/hosted.md#the-sample-project) is written while nami runs. And a machine somebody stopped stays stopped, whoever calls it |
| `Host = "nami.otel.cc"` in the health check | The check would name the machine's IP address, and nami answers only to its own names |
| `NAMI_HOSTED_STORE_MB = 2000` | Leaves a third of the volume for the write-ahead log, for what questions write to disk (256 MB at most) and for blocks DuckDB has not used again yet |
| `NAMI_HOSTED_CPU_PERCENT = 6` | A shared processor may run 6.25 % of the time, and up to 500 saved seconds beyond that. nami's own share is 6 % with an hour saved up, 216 seconds, so that nami refuses in words before Fly.io slows it down |
| `NAMI_HOSTED_ANSWER_MB_PER_DAY = 100` | The price, below |

The smaller numbers cost visitors something. One who asks the three example questions takes 0.22 MB of answers. The sample may use half of a day's
100 MB: some 230 visitors in a row, then about 19 an hour. The store holds about 125 projects at their monthly cap.

**One machine and one volume** also mean: when the server in Frankfurt fails, nami is away, and what it stored may be gone. Fly.io advises two of each. Here
that is accepted: telemetry lives 14 days, and a person makes a new project in a minute.

## What it costs

Prices of 2026-12-23. A machine in Frankfurt costs 1.153846 times the base price; the base is 0.0030474 USD an hour for `shared-cpu-1x` with
256 MB, and more memory is 6.003072 USD for a GB and 30 days ([fly.io/pricing](https://fly.io/pricing/)). The same sum gives the 7.73 USD
that [Fly.io's documentation](https://docs.fly.io/about/pricing) names for 1 GB in Frankfurt.

| | 30 days | 31 days |
| --- | --- | --- |
| The machine, 512 MB | 4.263 USD | 4.406 USD |
| The volume, 3 GB for 0.15 USD each | 0.450 USD | 0.465 USD |
| Answers at their limit, 100 MB a day for 0.02 USD a GB | 0.060 USD | 0.062 USD |
| Addresses (shared IPv4, IPv6) and the certificate, one of the account's first ten | 0 | 0 |
| **Sum at the limits** | **4.773 USD** | **4.933 USD** |

Ten days are about 1.60 USD. Traffic that comes in costs nothing.

**What no limit covers** is the traffic of requests nami refuses: a thousand a second for a whole month would be about a terabyte, some 20 USD.
Fly.io has no limit that stops a machine, and its spend alert does not cap the bill ([Cost management](https://docs.fly.io/about/cost-management)). With the machine's fixed price that traffic is the one thing that can grow.

On Fly.io's Free plan, which wants a card on file, 5 USD of usage a month are free for the whole account, and all its volumes together may have 5 GB.
When the 5 USD are used up the account moves on to the plan that bills what is used.

## Before the first deploy

Three things are the account owner's:

1. **The contract.** nami keeps other people's data at Fly.io, and the privacy page says that Fly.io works on the operator's behalf. Fly.io's data processing
   agreement is signed by them already and becomes active when the customer signs it: [fly.io/documents](https://fly.io/documents).
2. **The name and the address** that `/privacy` and `/support` show. They are secrets below and stand in no file of this repository.
3. **`/privacy`**, read as the person who answers for it. nami fills in the settings, the company and the place; that nobody opens the store without
   need and the section about the law are the operator's word.

## Steps

From a checkout of `main`. `fly` is Fly.io's command line; `fly auth whoami` says whose account it uses. Each step says what it should show.

```bash
fly config validate --strict                         # Configuration is valid

fly apps create nami-otel --org personal
fly secrets set --stage -a nami-otel NAMI_HOSTED_OPERATOR='<name>' NAMI_HOSTED_CONTACT='<email address>'

# The newest commit of main that has an image: a change of docs alone builds none.
token=$(curl -s 'https://ghcr.io/token?scope=repository:ancplua/nami:pull' | jq -r .token)
for commit in $(git log -30 --format=%H origin/main); do
  curl -sf -o /dev/null -H "Authorization: Bearer $token" -H 'Accept: application/vnd.oci.image.index.v1+json' \
    "https://ghcr.io/v2/ancplua/nami/manifests/sha-${commit:0:12}" && break
done
fly deploy --ha=false --image "ghcr.io/ancplua/nami:sha-${commit:0:12}"

fly status -a nami-otel                              # one machine, started, its check passing
fly volumes list -a nami-otel --json                 # one volume: size_gb 3, region fra, auto_backup_enabled false
fly ips list -a nami-otel                            # a shared IPv4 and an IPv6 address, no dedicated IPv4 (2 USD a month)
```

`--ha=false` matters on every deploy: without it Fly.io adds a spare machine with an empty volume of its own. Should `auto_backup_enabled` be `true`,
`fly volumes update <id> --scheduled-snapshots=false -a nami-otel` switches it off.

Then the name. In Cloudflare, zone `otel.cc`: a CNAME `nami` to `nami-otel.fly.dev`, **DNS only**. Behind Cloudflare's proxy Fly.io would see Cloudflare
as the caller, and all visitors would share the few new projects and wrong keys that one person has.

```bash
fly certs add nami.otel.cc -a nami-otel
fly certs check nami.otel.cc -a nami-otel            # issued
```

## How to see that it works

```bash
curl -fsS https://nami.otel.cc/health                                    # "status":"healthy"
curl -fsS https://nami.otel.cc/privacy | grep -o 'Frankfurt in Germany'  # nami knows whose server it is on
curl -fsS https://nami.otel.cc/.well-known/oauth-protected-resource/mcp  # "resource":"https://nami.otel.cc/mcp"
curl -s -o /dev/null -w '%{http_code}\n' -X POST https://nami.otel.cc/mcp   # 401
fly logs -a nami-otel --no-tail | tail -30                               # no error, no "Out of memory"
```

**Two callers are two.** Ten wrong keys close the page to the one who typed them. From a network with IPv4 and IPv6 the same machine is two callers:

```bash
wrong() { curl "-$1" -s -o /dev/null -w '%{http_code} ' https://nami.otel.cc/project -H 'Origin: https://nami.otel.cc' --data 'answer=delete&key=wrong'; }
for _ in 1 2 3 4 5 6 7 8 9 10 11; do wrong 4; done; wrong 6                # ten times 403, then 429; and 403 for the other address
```

A `429` at the end means that nami counts everybody as one: take the copy off the air, because five projects a day would then be all there are. The first
address may type keys again after 15 minutes.

**Claude.** Add `https://nami.otel.cc/mcp` as a custom connector in Claude on the web, press "Try it with sample data" and ask the
[three example questions](directory-submission.md#9-the-texts-for-the-connector-form); then the same in the desktop app and in Cowork. Create a project, send something to it, ask about it, delete it.

**Leave it running for a day before the submission.** Until then `changes_recent` dates every release of the sample by the moment nami filled in the
days before its start. A new machine also begins with 5 saved seconds of processor time and needs some two hours of rest for the full 500.

## Updating and going back

`fly deploy --ha=false --image …` with another image, forwards or back; `fly releases -a nami-otel --image` lists what ran. The machine stops, the new one takes the
volume, and nami is away in between.

**An image with another storage schema does not start on this volume**: nami does not rewrite a store and says "Use a new database". So compare
before a deploy, with the commit that runs and the one to come:

```bash
git diff --stat <running>..<next> -- src/nami.collector.storage/Generated internal/nami.collector.storage.generators src/nami.mcp/src/sign-in/store.ts
```

No output: go ahead. Otherwise read whether a table changed. If one did, the choice is to stay, or to begin again with an empty volume, which ends every project there is.

## Switching it off

**For good, so that it costs nothing any more:**

```bash
fly apps destroy nami-otel
```

That deletes the machine, the volume, any snapshots, the addresses, the certificate and the secrets, and Fly.io bills none of them from then on
([Delete an app](https://docs.fly.io/apps/delete)); the days until then are on the next invoice. Afterwards remove the CNAME `nami` in Cloudflare. If the directory lists nami, or a submission is
under way, withdraw that first: its **Connect** would lead nowhere.

What is lost: every project with its telemetry and its two keys, and every connection of Claude to one. Nobody can bring them back, there is no
backup. Whoever sends to nami gets an error, and Claude no longer reaches the connector. Nothing in this repository is lost; a new copy starts with these steps.

**For a while:** `fly machine stop <id> -a nami-otel`, and `fly machine start <id> -a nami-otel` later. Projects stay, because their days count only while nami runs. It still
costs the volume's 0.45 USD a month and 0.15 USD for each GB of the image.

## The size

Measured on 2026-12-23 on GitHub's runners (Linux, amd64) with [`hosted_cost.py`](../eng/scripts/hosted_cost.py) and the image of 4aec7c53, in a container
with one processor and 448 MB, because the system of a machine with 512 MB needs some of them itself. "Worst questions" are nine, each asked of a
project filled with the shape that is worst for it; "refused" means that nami answers "The question reads more than nami holds in memory for one" and goes on.

| Swap | `DOTNET_GCHeapHardLimit` | Worst questions | Most swap used | Killed for memory |
| --- | --- | --- | --- | --- |
| 512 MB | 320 MiB, the hosted mode's own | 4 answered, 5 refused | 224 MB | never |
| 512 MB | 192 MiB | 2 answered, 7 refused | 58 MB | never |
| 512 MB | **160 MiB** | 2 answered, 7 refused | 0 | never |
| none | 160 MiB | 2 answered, 6 refused, 1 unanswered | | **once**, and nami was gone |

So swap is what keeps nami alive, and the smaller heap is what keeps nami from using it: this machine's disk moves 16 MiB a second, and 224 MB
would take longer than the 10 seconds a question may.

Ordinary questions are not refused: with forty projects at their cap of 40,000 records, 160 MiB and swap, each of eight tools answered a full project in 12 ms to 1.5
seconds, nothing was swapped, the store took 633 MB, and nami held 153 MB at rest. With 320 MiB the same questions swapped 163 MB. With the processor held at
6.25 %, as after a long flood, a project of 4,000 records got its answers in 0.2 to 6.7 seconds.

```bash
python3 eng/scripts/hosted_cost.py --image ghcr.io/ancplua/nami:latest --what attack --memory 448 --swap 512 --cpus 1 --set DOTNET_GCHeapHardLimit=0xA000000
```

If it does not hold after all, `memory = "1gb"` and no `DOTNET_GCHeapHardLimit` is what [the hosted mode was measured with](specs/hosted.md#what-it-costs). In Frankfurt that is
7.73 USD in 30 days, so ten days are about 2.75 USD with the volume, and a month is above the agreed 5 USD.

## What Fly.io's pages say

Read on 2026-12-23. The privacy page (`src/nami.mcp/src/hosted/site.ts`) says about Fly.io only what stands here, so whoever finds one of them changed
changes both.

| What | Where |
| --- | --- |
| A request lands on the edge server closest to the caller and goes from there to the machine | [Fly Proxy](https://docs.fly.io/reference/fly-proxy) |
| `Fly-Client-IP` is the caller's address as the proxy sees it. With another proxy in front it is that proxy's | [Request headers](https://docs.fly.io/networking/request-headers) |
| Tried at Fly.io's public echo page `debug.fly.dev`: a forged `Fly-Client-IP` comes back replaced, a forged `X-Forwarded-For` stays in front, and its last entry is an address of Fly.io's own | |
| `FLY_APP_NAME` and `FLY_REGION` are set in every machine; `fra` is Frankfurt, Germany | [Runtime environment](https://docs.fly.io/machines/runtime-environment), [Regions](https://docs.fly.io/reference/regions) |
| The folder of a volume gets the user and group of the image. Said by one of the staff in 2021 and so in the published source of what starts a machine | [Forum](https://community.fly.io/t/fly-volumes-getting-permission-denied/1773/2), [`init`](https://github.com/superfly/init-snapshot/blob/public/src/bin/init/main.rs) |
| In general the proxy does not store a record of a request; logs and metrics lie in the USA, which cannot be changed. Said by one of the staff on 5 September 2026 | [Forum](https://community.fly.io/t/28598/2) |
| When the proxy itself fails, that shows in the app's log. Said by one of the staff in 2021 | [Forum](https://community.fly.io/t/seeing-requests-to-the-fly-proxy-in-the-logs/2318/2) |
| An app's log is what it prints, kept for 7 days | [Logging overview](https://docs.fly.io/monitoring/logging-overview), [Search logs](https://docs.fly.io/monitoring/search-logs) |
| Fly.io acts as a processor for the data in an app, and the customer is the controller. It is certified under the EU-U.S. Data Privacy Framework | [Privacy statement](https://fly.io/legal/privacy-policy/) of 24 October 2026 |
| The data processing agreement is signed by Fly.io and becomes active when the customer signs it | [Compliance](https://fly.io/compliance/) |
| The companies that work for Fly.io, with new ones named 30 days ahead | [Sub-processors](https://fly.io/legal/sub-processors/) |
| Volumes are encrypted at rest and lie on one server; `shared-cpu-1x` moves at most 16 MiB a second | [Volumes](https://docs.fly.io/volumes/overview) |
| A shared processor: 6.25 %, 5 seconds saved at the start, 500 at most | [CPU performance](https://docs.fly.io/machines/cpu-performance) |
| `scheduled_snapshots`, `kill_signal`, `kill_timeout`, `swap_size_mb`, the headers of a check | [fly.toml](https://docs.fly.io/reference/configuration) |
| Naming the `Host` of a check works. Said by two users in 2024, not in the documentation | [Forum](https://community.fly.io/t/22709) |

## Not tried

Everything that needs the deploy: that nami starts there and writes to its volume as `app`, that the check passes under its `Host`, that Fly.io names
the caller to nami as it does to its echo page, the memory a machine of 512 MB really leaves, and Claude on the web, in the desktop app and in Cowork against the address.
