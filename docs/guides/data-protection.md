# Data Protection and stored data

Whether the library encrypts anything, which choices you have, why the Data Protection key ring matters
when you use it, where to keep it, how to protect it at rest (Azure Key Vault in particular), and what
to do about the other stored data. The sample behaviour is specified in REF-010 and REF-026 to REF-028;
the decision is [DD-12](../decisions/DD-12-optional-request-protection-and-owner-options.md).

## Request protection is optional

The library can encrypt **the stored request only**: the tool name, arguments and owner of a queued
task. It does so only when you ask for it, in one of two ways. Everything else works the same either way.

| You do | What is stored | Needs |
|---|---|---|
| nothing (default) | the request as plain JSON; one warning at start says so | nothing |
| `o.UseDataProtection()` | the request encrypted with ASP.NET Core Data Protection | `AddDataProtection()`, and outside Development a key ring all instances share (sections below) |
| register your own `IMcpTaskRequestProtector` | the request as your protector returns it | whatever your protector needs; a registered one wins over `UseDataProtection()` |

It does **not** encrypt anything else it stores, in any mode. Results, errors, questions asked of the
caller, answers and status messages are written to the task database as they are. If your tools put
sensitive text into any of these, protect it yourself (see **Other stored data**).

Switching between plain and protected, or to another protector, needs the queue drained first: an
instance refuses a stored request written in the other format, and that task fails with a clear
message (DD-12).

### A custom protector

The interface works on bytes (the UTF-8 JSON of the request). Every instance must be able to unprotect
what any instance protected, and `UnprotectAsync` must throw on data that is not authentic. A sketch that
wraps a key vault client; `IKeyVaultClient` stands for whatever client your vault offers:

```csharp
using McpTasks.Durable.Hosting.Contracts;

public interface IKeyVaultClient
{
    ValueTask<byte[]> EncryptAsync(ReadOnlyMemory<byte> plain, CancellationToken ct);
    ValueTask<byte[]> DecryptAsync(ReadOnlyMemory<byte> encrypted, CancellationToken ct);   // throws if tampered
}

public sealed class VaultRequestProtector(IKeyVaultClient vault) : IMcpTaskRequestProtector
{
    public ValueTask<byte[]> ProtectAsync(ReadOnlyMemory<byte> plain, CancellationToken ct)
        => vault.EncryptAsync(plain, ct);

    public ValueTask<byte[]> UnprotectAsync(ReadOnlyMemory<byte> stored, CancellationToken ct)
        => vault.DecryptAsync(stored, ct);
}

// Registration, before or after WithDurableTasks:
builder.Services.AddSingleton<IKeyVaultClient, MyVaultClient>();
builder.Services.AddSingleton<IMcpTaskRequestProtector, VaultRequestProtector>();
```

The contract is in `src/McpTasks.Durable/Hosting/Contracts/README.md`. With a custom protector the key ring sections below
do not apply.

## Why the key ring matters (`UseDataProtection()` only)

The sections from here to **Backup and restore** apply only when you call `UseDataProtection()`.

- **Every instance must decrypt any queued request.** A request can be stored by one instance and
  claimed by another, or by the same one after a restart. All instances therefore need the same key
  ring.
- **The same application name on every instance.** Data Protection isolates by application name; by
  default it is derived from the content root path, which differs between hosts. Call
  `SetApplicationName` with one value everywhere. The library does not check this.
- **Retired keys must stay readable** for as long as a request encrypted with them can still wait in
  the queue. Never delete keys from the store on a timer shorter than that.
- **The startup guardrail checks only that a shared store is configured** (outside Development).
  It does not check that the keys are protected at rest, that the application name is equal, or that
  the store is reachable by every instance.

## Where to keep the key ring

| Store | Use when | Trade-offs |
|---|---|---|
| The task database (the samples; table `mcp_server.data_protection_keys`) | You already run the database and want no extra moving part. | One place to back up and restore, every instance reaches it. The keys sit next to the data they protect, so protect them at rest (below). |
| Blob storage (`Azure.Extensions.AspNetCore.DataProtection.Blobs`, `PersistKeysToAzureBlobStorage`) | Azure hosts, the key ring should survive a database restore to an older point. | Another dependency and permission to manage; its availability is needed at startup. |
| Redis (`Microsoft.AspNetCore.DataProtection.StackExchangeRedis`, `PersistKeysToStackExchangeRedis`) | You already run a durable Redis. | Keys are lost if Redis is not persistent; do not use an evicting cache. (not verified) |
| File share (`PersistKeysToFileSystem`) | **One host only** or a lab. | Not shared across hosts unless the share is, and then locking and permissions are yours. Not for a multi-instance deployment. |

The samples' store (`DatabaseKeyRing`, for PostgreSQL and SQL Server) is sample code you can copy;
it is not part of the library.

## Protecting the keys at rest

Without protection the keys are stored as readable XML. Anyone who can read the table can decrypt
stored requests. Wrap the keys with a key that stays outside the store.

### Azure Key Vault with a managed identity

The key ring stays where it is; each key is wrapped with one Key Vault key (an RSA key that can wrap
and unwrap). The identity of the app needs only the permission to wrap and unwrap with that one key,
for example the built-in role Key Vault Crypto Service Encryption User assigned on that key.
Nothing secret is configured: authentication is the managed identity.

```csharp
using Azure.Core;
using Azure.Extensions.AspNetCore.DataProtection.Keys;
using Azure.Identity;
using Microsoft.AspNetCore.DataProtection;

var keyId = new Uri(builder.Configuration["DataProtection:KeyVaultKeyId"]!);
TokenCredential credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
{
    ManagedIdentityClientId = builder.Configuration["DataProtection:ManagedIdentityClientId"],
});
builder.Services.AddDataProtection()
    .SetApplicationName("my-mcp-server")
    .ProtectKeysWithAzureKeyVault(keyId, credential);
```

The packages are `Azure.Extensions.AspNetCore.DataProtection.Keys` and `Azure.Identity`. Leave
`ManagedIdentityClientId` empty to use the system-assigned identity or the default chain.

Notes:

- `DefaultAzureCredential` tries several sources in turn, including developer sign-ins (Azure CLI,
  Visual Studio). That is what lets you run locally with your own sign-in; in Azure the managed
  identity is used. Narrow the chain if you want to forbid the other sources.
- Use a key identifier with or without a version. Without one, Key Vault uses the current version;
  keys wrapped under an older version are unwrapped by the version recorded with them, so keep old
  versions enabled until no key depends on them. (not verified)
- **Run `migrate` and the servers with the same setup.** Both wrap and unwrap through Key Vault, so
  the identity that runs `migrate` needs the permission too.
- A key ring that was stored unprotected stays readable; new keys are wrapped. To wrap the existing
  ones, let the ring rotate (below). (not verified)
- If Key Vault is unreachable at start, the keys cannot be unwrapped and requests cannot be
  decrypted.

**In the samples** set two optional settings (both samples use the same names, see their
READMEs):

| Setting | Meaning |
|---|---|
| `Sample__DataProtection__KeyVaultKeyId` | The full key identifier, `https://<vault>.vault.azure.net/keys/<name>`, version optional. Malformed: the start fails and names the setting. Unset: unprotected keys, and a warning at start outside Development. |
| `Sample__DataProtection__ManagedIdentityClientId` | Client id of a user-assigned managed identity; empty means the default credential chain. |

### A certificate

```csharp
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

using var certificate = X509CertificateLoader.LoadPkcs12FromFile("keyring.pfx", "password");
builder.Services.AddDataProtection()
    .SetApplicationName("my-mcp-server")
    .ProtectKeysWithCertificate(certificate);
```

Every instance needs the certificate with its private key. Where the password and the file come
from is your secret management. Keep the old certificate available when you replace it
(`UnprotectKeysWithAnyCertificate`). The certificate's own expiry is not the keys' lifetime.

### Platform key protection

On Windows, `ProtectKeysWithDpapi` or `ProtectKeysWithDpapiNG` bind the keys to one machine or
account; that does not fit a ring shared by several hosts. A secret store that only encodes the
values (for example as base64) does not protect the keys from whoever can read it.

## File share for one host only

```csharp
using Microsoft.AspNetCore.DataProtection;

builder.Services.AddDataProtection()
    .SetApplicationName("my-mcp-server")
    .PersistKeysToFileSystem(new DirectoryInfo("/var/keys"));
```

Use it for one host. Several instances on one host may share the directory; instances on
different hosts need a store they all reach.

## Rotation

Data Protection creates a new key before the active one expires (default lifetime 90 days) and
keeps the old ones for decrypting.

```csharp
builder.Services.AddDataProtection().SetDefaultKeyLifetime(TimeSpan.FromDays(90));
```

- A longer or shorter lifetime changes how often a key is created, not how long old keys stay
  readable. They stay as long as they are in the store.
- Rotating the Key Vault key (a new version) or the certificate is separate from rotating the ring.
  Keep the old versions or certificates until you have checked that no stored key depends on them.
- Deleting old ring keys is safe only when no queued request can still be encrypted with them. A
  request can wait for as long as your longest queue time plus its retention.

## Backup and restore

- Back up the key ring with the task data, or at least keep it: a restored task database without its
  keys cannot decrypt the queued requests in it (they will fail when claimed).
- With the keys in the task database, a point-in-time restore restores both. With the keys elsewhere,
  restore both to a compatible point, and keep every key that existed in that range.
- With Key Vault, also keep the Key Vault key (soft-delete and purge protection on; keep the
  recovery path tested). If the wrapping key is lost for good, the ring cannot be unwrapped and
  the stored requests are unreadable.
- Test a restore: start an instance against the restored data and run a queued task.

## Other stored data

Results, errors, questions, answers and status messages are not encrypted by the library, as said
above. What you can do, by layer:

- **Do not put secrets in them.** The cheapest control. Return identifiers, not content.
- **Encrypt at the application layer** the values your tools return or ask, if they are sensitive,
  with a key you manage.
- **Encryption at rest of the database.** The provider-specific options below protect the files and
  backups, not the data from a database user who can read the tables.
  - Azure Database for PostgreSQL and Azure SQL Database encrypt storage at rest by default with
    service-managed keys, with an option for customer-managed keys in Key Vault. (not verified)
  - SQL Server: Transparent Data Encryption protects files and backups; Always Encrypted protects
    individual columns from the server, but the library's own columns are not designed for it.
    (not verified)
  - PostgreSQL has no built-in transparent data encryption in the community server; use storage or
    disk encryption, or an extension or managed service that offers it. (not verified)
- **Backups and logs.** Encrypt backups; do not log task payloads.

## Checklist

- [ ] Decision made: plain requests (the default), `UseDataProtection()` or a custom
      `IMcpTaskRequestProtector`; the start log shows the warning only if plain was meant.
- [ ] Queue drained before switching between plain and protected, or to another protector.
- [ ] With `UseDataProtection()`: one shared key store, reachable by every instance and by `migrate`.
- [ ] The same `SetApplicationName` value everywhere.
- [ ] Keys protected at rest (Key Vault, certificate or platform), the same setup for `migrate` and
      the servers.
- [ ] The identity has only wrap and unwrap on the one key.
- [ ] No secret in configuration for Key Vault access.
- [ ] Old keys, key versions and certificates kept while queued requests can still need them.
- [ ] Key ring and Key Vault key included in backup and recovery, restore tested.
- [ ] Decision made about results, errors, questions, answers and status messages (not encrypted by the
      library).
- [ ] With `UseDataProtection()`: the start log shows no warning about an unprotected key ring.

Items marked "(not verified)" are statements about providers and Azure that have not been checked
against a real deployment or the current vendor documentation. Check them before relying on them.
