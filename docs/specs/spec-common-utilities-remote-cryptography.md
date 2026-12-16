---
created: 2026-12-13
status: draft
---

# Remote cryptographic operations

Placeholder for a future design. An application can ask a key service such as Azure Key Vault to sign data while the private key stays in the service. One use case is signing an OAuth client assertion with a non-exportable key.

Explore named key references, supported operations, key rotation, and failure handling. Define which integrations can use a remote signer and which require a [certificate](spec-common-utilities-certificates.md) with a locally accessible private key.
