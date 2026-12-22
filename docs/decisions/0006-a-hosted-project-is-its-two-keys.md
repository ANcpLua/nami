# 0006. On the hosted nami a project is its two keys: no accounts and no paid plan

- Status: accepted
- Date: 2026-12-22
- Decided by: Alexander

## Question

Decision 0003 lists nami in the Claude Directory as one hosted service with accounts, a free cap and one paid plan above
it. Sign-in exists since 2026-12-22, but it only lets in who already holds a key. How does a stranger who finds nami in the
directory get a project of their own, without work for Alexander and without a bill that grows with strangers?

## What mattered

- Anthropic asks a listed connector to collect only what its function needs and to say in a privacy policy what it
  collects, uses and keeps (Software Directory Policy of 27 Oct 2026, 1.E and 3.A). It names no retention period and does
  not ask that users have an account.
- An account needs an email address or another provider, a way back for a lost password, and somebody who answers. A paid
  plan needs a payment provider, invoices and support. nami has one developer and no revenue.
- Alexander's account at the host has a hard limit. When it is reached every service there stops, others included. Memory is
  the largest part of the price (Railway, 22 Dec 2026: 10 USD for a GB and month, 20 USD for a processor core).
- What makes a hosted nami dear is not how many projects it has but what is stored, asked and sent at once.

## Options

- **Accounts and a paid plan**, as in 0003. A lost key can be replaced and a heavy user can pay. Personal data, payment
  and support for a service that has not one user yet.
- **An account at another provider** (GitHub, Google). No password of our own, but a name and an address of everybody, and
  a dependency decision 0002 rejected.
- **Two keys and nothing else.** A person presses a button and gets a key that reads and deletes and a key that sends.
  nami knows nothing about them. A lost read key is a lost project, and nobody can be told apart from anybody else.

## Decision

The third. On a hosted copy (`NAMI_HOSTED=on`, off by default) a person creates a project on nami's own page and sees its
two keys once. Whoever holds the read key can read the project and delete it with everything in it. There are no
accounts, no email addresses, no payment and no paid plan. Every limit refuses and says so, and none of them costs more.
Whoever needs more runs their own copy, as decision 0001 has it. How it works and what it keeps:
[specs/hosted.md](../specs/hosted.md).

This replaces the accounts and the paid plan of decision 0003. Its other half stands: one hosted service under one
address, listed in the directory, beside the way to run one's own.

## Consequences

- nami cannot give a lost key back, cannot tell a person's projects from another's, and cannot warn anybody by mail.
- People who want to fill the copy can, from enough addresses. The limits hold the bill, not the room: a full copy refuses
  everybody until records expire or the operator removes projects.
- The privacy policy can be short, because the list of what is kept is.
- What the hosted copy needs from Alexander is a host, an address, a privacy policy and a contact, once.
