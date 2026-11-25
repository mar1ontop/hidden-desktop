# Supabase and cloud security

This desktop app can use optional account and cloud features. The desktop is an untrusted client: users can inspect or modify anything shipped with it. Cloud services must authenticate each request, authorize it for the signed-in user, validate all inputs, and enforce access rules on the server.

This source snapshot contains the desktop client only. Backend implementation and deployment artifacts are maintained separately and are not included here. The client may contain public service configuration needed to contact a cloud service; public configuration is not an authorization boundary and must never grant privileged access by itself.

## Credential handling

- Never place service-role credentials, database passwords or URLs, signing keys, bot tokens, or other privileged secrets in the desktop, source control, screenshots, logs, crash reports, or release assets.
- Keep server secrets in the hosting provider's secret manager. Restrict access to production secrets and rotate them promptly if exposure is suspected.
- Treat public client keys as public. Apply server-side authorization and database access policies regardless of whether a request includes a valid public key.
- Keep local secret files out of version control. Use placeholders in examples and check staged changes before publishing.

## Access control

- Enable row-level security for tables reachable by client credentials. Grant only the minimum required privileges and write policies that scope every operation to the authenticated owner or intended public data.
- Do not trust client-supplied user IDs, roles, ownership fields, or claims. Derive identity from verified authentication and enforce authorization on every server operation.
- Validate type, size, and allowed values for every request. Add rate limits and safe error handling to public endpoints.
- Keep privileged database operations in trusted server-side code. Avoid exposing administrative functions through client-callable endpoints.
- Review authentication, session invalidation, account deletion, and ownership transitions together so stale work cannot cross accounts.

## Operating a separately managed backend

Backend operators should use the private operational repository and the current official Supabase documentation. Review schema and policy changes before applying them, back up production data as appropriate, and verify the deployed environment after each change. Do not copy production credentials or private identifiers into this client repository or its public issue reports.

The client repository intentionally does not document backend endpoint names, project identifiers, database schema, migration inventory, secret names, or deployment commands. Those details belong in access-controlled operational documentation.

## Official references

- [Supabase Edge Function secrets](https://supabase.com/docs/guides/functions/secrets)
- [Securing Edge Functions](https://supabase.com/docs/guides/functions/auth)
- [Postgres row-level security](https://supabase.com/docs/guides/database/postgres/row-level-security)
- [Supabase CLI v3 migration guide](https://supabase.com/docs/guides/local-development/cli/migrating-to-v3)

