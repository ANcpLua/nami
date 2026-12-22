# How nami reaches Claude, and who pays

Written on 10 November 2026. This file holds the wording for the public page, so none of
it depends on anyone's memory; what the directory listing needs moved to
[directory-submission.md](directory-submission.md) on 22 December 2026. Nothing here
was built yet as of that 10 November 2026 draft except running nami locally (for the current
prebuilt GHCR container image and Railway template status, see [README.md](../README.md),
"Deploy on Railway", and [docs/deploy-railway.md](deploy-railway.md)); each part of the page
lists what must be true before it is published.

What is decided, and why, is in [decisions/](decisions/README.md). This file only
holds the page.

## Rules for whoever edits the page

1. **Free first.** The local way comes first, is documented in full, and is never
   made worse to push a paid way. Caps exist only on the service Alexander pays for.
2. **Say who pays whom.** The sentence about Railway's share stays directly under the
   deploy button, in normal text size.
3. **Stay host-neutral.** The page gives generic instructions that work at any
   container host. Another host is named only after it has been tested.
4. **Recommend by the reader's situation.** The table sends someone who only uses
   Claude Code to the free local way. It never sends everyone to the button.
5. **No number without a measurement.** The monthly cost and the caps are filled in
   from measured values, with the date.

## The page: "Ways to run nami"

nami is free to run yourself. Where it has to run depends on where you use Claude.

| You use Claude in | Run nami | Cost to you |
| --- | --- | --- |
| Claude Code or Cowork, on your own computer | On that computer. Claude starts it for you. | Free |
| Claude chat on the web or in the desktop app, and your computer is usually on | On your computer, reachable through a tunnel | Free. It works while the computer is on. |
| Claude chat anywhere, at any time | Your own copy at a host | What the host charges: about `<measured amount>` a month for a small always-on service |
| Anywhere, with no setup | The hosted service | Free, up to 40,000 records or 100 MB a month |

Claude chat on the web and in the desktop app can only reach a server
on the internet, never a program on your computer. That is how Claude works, and it
is the only reason the last three ways exist.

### On your own computer

Claude Code starts nami and talks to it directly:

```bash
claude mcp add --env NAMI_OTLP_AUTH_MODE=Unsecured --transport stdio nami -- "$PWD/artifacts/publish/nami-mcp" --engine "$PWD/artifacts/publish/nami" --stdio
```

Your telemetry stays in a file on your disk. Nothing leaves the machine.

nami runs natively on macOS and Linux. On Windows, run it in WSL2 (the Linux build) or as
the Linux container under Docker Desktop; there is no native Windows build.

On Windows with Docker Desktop, in the repository folder, with your keys in `.env`
(README, "Run in a container"):

```bash
docker compose up -d --build
claude mcp add --transport http nami http://127.0.0.1:5100/mcp --header "x-otlp-api-key: <read key>"
```

The container does not speak stdio: Claude Code connects over Streamable HTTP with a read key, and
applications send to `http://127.0.0.1:4318` with an ingest key. The data lives in the named
volume `nami-data`; only one nami can have it open, so a second container on the same volume does
not start. If an OpenTelemetry Collector forwards to nami, cap its batch at 512
(`send_batch_max_size: 512`).

*Before publishing:* true today for Claude Code. Check Cowork once, and replace the
build paths with the install command when a packaged release exists. The commands and the
Windows note come from the README ("Connect an agent", "Run in a container"): change them there
first, then copy them here.

### Your computer, through a tunnel

nami runs on your computer and a tunnel gives it an address on the internet, so
Claude chat can reach it. You sign in before Claude gets any data. It stops working
when the computer sleeps or is off.

`<steps: start nami with its public address set, start the tunnel, add the address in Claude under Customize, Connectors>`

Send telemetry to nami over OTLP/HTTP on port 4318 on the same computer. The tunnel
carries only the connection to Claude.

*Before publishing:* the steps are run end to end with one named tunnel product from
Claude on the web, which nobody has done yet, and the page says which product that was.
The sign-in they need exists since 22 December 2026 ([specs/sign-in.md](specs/sign-in.md)).

### Your own copy at a host

nami is one container. It needs one volume for its data and these ports: 5100 for
Claude, 4318 for telemetry over HTTP, 4317 for telemetry over gRPC. Any host that
runs a container with a volume works:

`<generic run command with the image name, the volume and the public address>`

The image runs as the user `app`, not as root, and keeps its data in `/data`. A host that
mounts the volume owned by root has to say so: on Railway the service sets
`RAILWAY_RUN_UID=0` (`.railway/railway.ts`), because Railway mounts volumes as root and a
non-root image cannot write to them otherwise.

We test on Railway and keep a one-click template there:

[![Deploy on Railway](https://railway.com/button.svg)](https://railway.com/deploy/nami?referralCode=tvvO17&utm_medium=integration&utm_source=template&utm_campaign=generic)

If you deploy with this button, Railway pays us a share of what you pay them: up to 25%
of what this template's usage costs, and, if you open your Railway account through the
link, 15% of your invoices in the first 12 months. It costs you nothing extra and helps
fund nami; a new account gets 20 USD in Railway credits. Deploying the same container
yourself, there or anywhere else, works exactly the same.

Your telemetry stays in your own account at the host. We cannot see it.

*Before publishing:* a public container image exists; the template deploys with no
account, project or id of Alexander in it; sign-in works on the deployed copy; the
monthly amount in the table comes from a week of measured use on the smallest
setting that works. The template is published, and the sentence above was checked against
Railway's terms on 22 December 2026 ("Where the numbers and claims come from"); check it
again on the day the page goes out.

### The hosted service

We run nami for you, and it is free. Add its address to Claude, press "Create a project" and save the two keys the page
shows you: one lets Claude read, one lets your programs send. There is no account and we ask for no email address. A
project takes up to 40,000 records or 100 MB a month and keeps them for 14 days. Above that nami refuses new records until
the next month, and answers that cover this time say what is missing; there is nothing to pay. You can delete your project with everything in it at
any time, with its read key. Lose that key and the project is lost: we cannot give it back.

Your telemetry is stored in Amsterdam, in the EU. What we keep and for how long: `https://nami.otel.cc/privacy`. To look around first, press "Try it with sample
data": a made-up web shop, and you send nothing.

*Before publishing:* the mode is built ([specs/hosted.md](specs/hosted.md), decision 0006), with its limits in the engine;
its pages and the sample project are part of it since 22 December 2026. Missing are a host at the public address, the contact address, and Alexander's word on the privacy page.

## The directory listing

What the listing needs, field by field, and where nami stands: [directory-submission.md](directory-submission.md).

## Where the numbers and claims come from

- Local servers are ignored in chat and loaded in Cowork and Claude Code: Anthropic,
  "Plugin feature support across platforms".
- Listing requirements: the pages listed in
  [directory-submission.md](directory-submission.md#pages-read).
- Railway's two programs behind the deploy button, read on 22 December 2026. Kickback
  (https://docs.railway.com/templates/kickbacks): 15% of the usage cost of a template's
  deployments and 10% more for answering support questions, paid as Railway credits or
  in cash, withdrawals from 100 USD. Affiliate, for the `referralCode` in the link
  (https://docs.railway.com/community/affiliate-program): "Anyone that signs up from
  your link will receive $20 in Railway credits", and "15% commission on the first 12
  months of invoices from the new customer". Its post of 5 December 2025 reports almost
  1 million USD paid in total, two authors above 100,000, six above 10,000 and thirty
  above 1,000. It is a bonus, not a plan for income.
- The cap that rejects instead of billing is how two products in the same field do
  it: telemetry.dev (free: 30,000 records a month, rejected above 36,000, 14 days,
  one project; first paid plan 25 USD) and Langfuse (free: 50,000 a month, 30 days,
  "Additional usage is not available"; first paid plan 29 USD; self-hosting free).
- The cost of a small always-on service at Railway was estimated at about 3 USD a
  month from its published rates. It has not been measured.

## Still to do before the page is published

- Measure the monthly cost of a small always-on copy and of one capped hosted
  project, and fill the placeholders from the measurements.
- Have the sentence under the deploy button checked: in the EU a commercial tie has
  to be recognizable to the reader.
