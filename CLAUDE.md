# CLAUDE.md — Job Hunter Bot

Personal Telegram assistant for a job search: Djinni and LinkedIn e-mails through the Gmail API, DOU through RSS.
Rule prefilter, cheap-model scoring, fit × freshness priority, application drafts, CV tailored per vacancy (PDF),
follow-up reminders. It sends nothing on its own: a Djinni application goes out only on the owner's explicit
«📨 Подати» tap on a draft they have seen (one tap = one vacancy, never in bulk or on a schedule).

## Rules
- .NET 10, nullable enabled, async/await with `CancellationToken`, no `.Result` / `.Wait()`, no God classes.
- `SystematiaBot.Core` has no references to Telegram, EF Core, HTTP or OpenAI. Infrastructure implements Core abstractions.
- Never invent library APIs (Telegram.Bot 22.x, OpenAI 2.x) — check the installed assembly.
- The bot answers only `Bot:OwnerId`. It works with a personal mailbox and CV: no demo mode, no data for strangers.
- Personal data (profile, e-mail fixtures, names, inbox ids) never goes into git. Test fixtures are sanitized copies.
- Third-party text (vacancies, recruiter messages) goes to the LLM in the user turn inside tags, never into the system prompt.
- Drafts are checked by `SkillGrounding`: the model may not claim technologies the profile does not have.
- CV tailoring returns ids only (projects, bullets, skill groups); bullet text always comes from the owner's CV JSON.
- The Djinni session (`Djinni:SessionId`) is a credential: env / user-secrets only, never logged. Apply only after an explicit tap.
- Djinni MCP (https://djinni.co/mcp, OAuth 2.1 + DCR + PKCE): refresh tokens may rotate, so the current one lives in
  data/djinni-mcp.json and only the bot itself refreshes it (never from scripts or other tools: that would invalidate the bot's copy).
  Tool schemas are dumped to data/djinni-mcp-tools.json on start; build tool calls against that file, not guesses.
- LinkedIn: only canonical `/jobs/view/{id}/` links are stored (tracking links carry personal tokens); job pages are never fetched.
- Secrets only via `dotnet user-secrets` (project `src/SystematiaBot.Bot`) or env vars / `.env`. Never in code, logs or commits.
- Code, comments, commits: English. Bot UI and README: Ukrainian.
- Commits: Conventional Commits (`feat(jobs): ...`, `fix(bot): ...`).
- No new NuGet packages without explaining why (Gmail is plain HttpClient on purpose).

## Layout
- `config/`, `prompts/` — repo root, copied to output by the Bot csproj.
- `data/`, `logs/` — runtime state at the repo root (git-ignored); `/app/data` in Docker.
- `src/SystematiaBot.Cli` — one-time `gmail-auth` (OAuth code + PKCE, loopback redirect).

## Commands
- Build: `dotnet build`
- Tests: `dotnet test`
- Run: `dotnet run --project src/SystematiaBot.Bot`
- New migration: `dotnet ef migrations add <Name> --project src/SystematiaBot.Infrastructure --startup-project src/SystematiaBot.Infrastructure --output-dir Persistence/Migrations`
