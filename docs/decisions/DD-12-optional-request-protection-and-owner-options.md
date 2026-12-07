# DD-12 · Optional request protection, and owner options

## Decision
**Request protection is optional.** The stored request (tool name, arguments, owner) is passed through an
`IMcpTaskRequestProtector` when one is in use. Without one the request is stored as plain JSON and the library
works the same. Two ways to use one:

- `o.UseDataProtection()` on the options: the protector built on ASP.NET Core Data Protection (the key-ring
  protector). The host configures the shared key ring as before.
- Registering its own `IMcpTaskRequestProtector` in DI, for example one that calls a key vault. A registered one
  wins over `UseDataProtection()`.

The format of a stored request is told by `tool_version`: `1` is a protected request, `2` is plain JSON. An
instance reads only the format its own configuration writes. With a protector it refuses `2`, because a protector
also guarantees that nobody but the library wrote the request; without one it refuses `1`, because it cannot read
it. A refused request fails the task with a clear message. No schema change.

**Owner options.** The owner of a task is still decided by one `IMcpTaskOwnerResolver`, and the interface stays
the replacement point. Three ready-made choices are set on the options, so the common cases need no class:

| Choice | Owner |
|---|---|
| default | the token's issuer and subject |
| `o.OwnerBy("<claim>")` | the token's issuer and the value of that claim (a tenant, an organisation) |
| `o.OwnerShared("<name>")` | one fixed owner for every caller; no authentication needed |

A resolver registered in DI wins over all three.

## Why
The key ring was the largest step of the first run: a host had to configure a shared key ring and an owner before
a task could run outside Development. Many first trials and internal servers on a trusted network need neither.
Both remain one line to switch on, and both stay required where they matter (tenant isolation, requests that carry
sensitive arguments).

## Cost
- The default stores requests unencrypted. The server logs one warning at start saying so, so that it is never
  silent. Results, answers and status messages were never encrypted (`docs/guides/data-protection.md`).
- Switching between plain and protected needs the queue to be drained first: rows written in the other format are
  refused. A deployment that changes the setting fails queued work, which is the same rule as DD-2.
- `OwnerShared` lets every caller who can reach the server see and cancel every task. The server logs one warning
  at start when it is chosen.
- It amends DD-3 ("no extension points in v1"): `IMcpTaskRequestProtector` is a public interface. It is the only
  one added; there is still no signal bus and no public cache.

## Revisit when
A deployment needs results or answers protected as well (the interface would grow a second use, or a second
interface), or a third owner scope is asked for by two users.
