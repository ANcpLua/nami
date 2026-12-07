export const meta = {
  name: 'nami-cleanup-audit',
  description: 'Verify each nami cleanup candidate at HEAD, try to break every proposed removal, and return one ledger. Read-only.',
}

// Optional args: { repo, ledger, extra }. Paths are relative to the nami checkout, where this project
// workflow runs; the ledger lives in the sibling reviewrequested checkout.
const repo = (args && args.repo) || '.'
const ledger = (args && args.ledger) || '../reviewrequested/handoff/agent-kit/docs/cleanup-ledger.md'
const extra = (args && args.extra) || 6

const readOnly = 'Read only: do not edit, build, run tests, commit, push or delete anything. Use git, grep, file reads and the repository history.'

const itemSchema = {
  type: 'object',
  required: ['id', 'title', 'where', 'claim'],
  properties: {
    id: { type: 'string' },
    title: { type: 'string' },
    where: { type: 'string' },
    claim: { type: 'string' },
  },
}

const inventorySchema = {
  type: 'object',
  required: ['groups'],
  properties: {
    groups: {
      type: 'array',
      items: {
        type: 'object',
        required: ['area', 'items'],
        properties: {
          area: { type: 'string' },
          items: { type: 'array', items: itemSchema },
        },
      },
    },
  },
}

const verdictSchema = {
  type: 'object',
  required: ['verdicts'],
  properties: {
    verdicts: {
      type: 'array',
      items: {
        type: 'object',
        required: ['id', 'status', 'evidence', 'action', 'risk', 'lane'],
        properties: {
          id: { type: 'string' },
          status: { type: 'string', enum: ['confirmed', 'refuted', 'changed', 'unverified'] },
          evidence: { type: 'string' },
          action: { type: 'string', enum: ['remove', 'replace', 'fix', 'keep', 'measure-first'] },
          risk: { type: 'string', enum: ['low', 'medium', 'high'] },
          lane: { type: 'string', enum: ['lead', 'builder', 'evaluator', 'contract-lane'] },
          files: { type: 'array', items: { type: 'string' } },
        },
      },
    },
  },
}

const challengeSchema = {
  type: 'object',
  required: ['id', 'safe', 'evidence'],
  properties: {
    id: { type: 'string' },
    safe: { type: 'boolean' },
    evidence: { type: 'string' },
    blockers: { type: 'array', items: { type: 'string' } },
  },
}

phase('Inventory')
log(`Repository ${repo}, ledger ${ledger}`)

const inventory = await agent(
  `${readOnly}

Read the cleanup ledger at ${ledger}. Collect every candidate whose id starts with C (they point into ${repo}) as {id, title, where, claim}.
Then search ${repo} at HEAD for at most ${extra} more candidates of the same kinds that the ledger does not list: dead configuration, orphaned files, unused dependencies, duplicate contract roots, stale documents that promise removed features, tests that assert constants. Give them ids X1, X2 and so on.
Group all candidates by area (contracts, storage, hosting, tests-and-gate, docs, build-and-toolchain), at most six groups.`,
  { label: 'inventory', schema: inventorySchema },
)

if (!inventory) log('The inventory agent returned nothing; relaunch the workflow.')
const groups = (inventory && inventory.groups) || []

phase('Verify')

const verified = await pipeline(groups, group =>
  agent(
    `${readOnly}

Verify these cleanup candidates in ${repo} at HEAD, area "${group.area}".
For each one, check the claim against the files, every caller and reference (code, MSBuild imports, scripts under eng/, CI workflows, generated outputs, tests, documents) and the git history.
Status: confirmed; refuted; changed (true for another reason, name it); unverified (name what is missing).
Give file:line evidence, the smallest safe action, its risk, the files it touches, and the lane: builder for product code, evaluator for tests and the gate, lead for documents and workspace, contract-lane for anything under contracts/ or generated from it.

Candidates:
${JSON.stringify(group.items, null, 2)}`,
    { label: `verify ${group.area}`, schema: verdictSchema },
  ),
)

const verdicts = verified.filter(Boolean).flatMap(result => result.verdicts || [])
const seen = {}
for (const v of verdicts) seen[v.id] = true
const missing = groups.flatMap(g => g.items).filter(item => !seen[item.id]).map(item => item.id)
if (missing.length > 0) log(`No verdict for ${missing.join(', ')}; relaunch the workflow to retry them.`)
const isRemoval = v => (v.status === 'confirmed' || v.status === 'changed') && (v.action === 'remove' || v.action === 'replace')
const removals = verdicts.filter(isRemoval)

phase('Try to break each removal')

const challenges = await pipeline(removals, v =>
  agent(
    `${readOnly}

Try to show that this change in ${repo} would break something.
Item ${v.id}, proposed action ${v.action}.
Evidence so far: ${v.evidence}
Files: ${(v.files || []).join(', ') || 'see the evidence'}
Look for users the verifier may have missed: reflection and source generators, MSBuild property and import chains, scripts under eng/, CI workflows under .github/, tests, documents that tests check, and the sibling repositories next to this checkout (..) that reference nami.
Answer safe=true only if you found no user. Otherwise list each blocker with file:line.`,
    { label: `challenge ${v.id}`, schema: challengeSchema },
  ),
)

const challengeById = {}
for (const c of challenges.filter(Boolean)) challengeById[c.id] = c

phase('Ledger')

const ready = []
const blocked = []
for (const v of removals) {
  const c = challengeById[v.id]
  if (c && c.safe) ready.push({ ...v, challenge: c.evidence })
  else blocked.push({ ...v, challenge: c ? c.evidence : 'no challenge result', blockers: c ? c.blockers || [] : [] })
}

const notRefuted = v => v.status !== 'refuted'
const fixes = verdicts.filter(v => v.action === 'fix' && notRefuted(v))
const measureFirst = verdicts.filter(v => v.action === 'measure-first' && notRefuted(v))
const kept = verdicts.filter(v => v.action === 'keep' && notRefuted(v))
const refuted = verdicts.filter(v => v.status === 'refuted')
const unverified = verdicts.filter(v => v.status === 'unverified')

log(`${verdicts.length} verdicts: ${ready.length} removals ready, ${blocked.length} blocked, ${fixes.length} fixes, ${measureFirst.length} measure first, ${kept.length} kept, ${refuted.length} refuted, ${unverified.length} unverified`)

return { repo, ready, blocked, fixes, measureFirst, kept, refuted, unverified, missing }
