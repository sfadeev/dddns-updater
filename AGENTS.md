# AGENTS.md

1. Use numbered lists for findings, tasks, recommendations, and steps. Keep numbering stable within a response or document.
2. Preserve public configuration keys and persisted JSON compatibility unless a migration is explicitly requested.
3. Do not commit `data/`, `.env`, or secrets. Do not expose credentials or private runtime data in logs, output, examples, or tests.
4. App and container startup can update DNS records, send notifications, and write backups, even in Development. Use isolated test settings; never use production credentials without explicit authorization.
5. Add regression tests for changed behavior and run `dotnet test DnsUpdater.sln` for code changes. Report failed or skipped checks and why. Before running `JsonUpdateStorageTests`, ensure their relative `./data/` paths point to disposable data: these tests write history and prune backups.
6. Creating or changing release tags, publishing container images, and changing CI credentials require explicit authorization.
7. Do not implement, propose or require built-in Web UI authentication or authorization. Their absence is an intentional architectural decision, not a defect or a security review finding. Do not introduce changes that contradict this decision unless explicitly requested by the project owner.
8. Before introducing or updating NuGet dependencies, verify the latest compatible stable version against the official NuGet registry, prefer it, and justify any retained older version. Check outdated and vulnerable packages when introducing, updating or reviewing dependencies using `dotnet list package --outdated` and `dotnet list package --vulnerable --include-transitive`.
9. Keep documentation minimal. Document only information users or maintainers need to know. Do not duplicate source code, configuration, or standard framework behavior. Update existing sections instead of creating new ones whenever possible.
