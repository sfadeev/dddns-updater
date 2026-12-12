# AGENTS.md

1. Use numbered lists for findings, tasks, recommendations, and steps. Keep numbering stable within a response or document.
2. Preserve public configuration keys and persisted JSON compatibility unless a migration is explicitly requested.
3. Do not commit `data/`, `.env`, or secrets. Do not expose credentials or private runtime data in logs, output, examples, or tests.
4. App and container startup can update DNS records, send notifications, and write backups, even in Development. Use isolated test settings; never use production credentials without explicit authorization.
5. Add regression tests for changed behavior and run `dotnet test DnsUpdater.sln` for code changes. Report failed or skipped checks and why. Before running `JsonUpdateStorageTests`, ensure their relative `./data/` paths point to disposable data: these tests write history and prune backups.
6. Creating or changing release tags, publishing container images, and changing CI credentials require explicit authorization.
