# Deployment reference

Copy and adapt. Compose has both SQL profiles, without a broker (polling mode); the Service Bus
broker is Azure only. The system tests
(`tests/McpTasks.SystemTests/README.md`) run against both locally.

| Folder | Owner | Content |
|---|---|---|
| `compose/` | reference | Docker Compose: `postgres` and `sqlserver` profiles, 2+ app instances, migrate job, Toxiproxy (REF-003). |
| `azure/` | cloud | Bicep and scripts for the Azure test environment (Azure SQL; Service Bus opt-in) and on-demand developer environments, and the setup instructions `azure/SETUP.md` (requirements `docs/specs/cloud.md`). |
`compose/` also starts the optional runtime board with the profile `board-postgres` or `board-sqlserver` (REF-014, REF-036).

Platform rules that every deployment must keep are in
`docs/architecture/11-packaging-and-deployment.md` §11.3.
