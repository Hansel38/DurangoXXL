# Launcher Account Authentication

## Storage and ownership

The server creates its account database beside the durable player/world saves:

`<AppData.BasePath>/auth/accounts.sqlite3`

With the standard repository launch settings this is:

`server/AppData-nx/auth/accounts.sqlite3`

Keep this file on the server. It is runtime state and is ignored by Git. Back it up with the server's other persistent data. Stop the server before making a simple file copy so SQLite has flushed its WAL, or use a SQLite online-backup tool.

The database stores:

- Account ID and email address.
- A per-account random password salt and PBKDF2-HMAC-SHA256 password hash (600,000 iterations); never the plaintext password.
- A stable server-side owner key that identifies the player's existing character saves.
- SHA-256 hashes of launcher session tokens and game access keys, with creation, expiry, and revocation timestamps.

Passwords are not written to launcher preferences, logs, `offserver.txt`, or the local session cache.

## Client storage

The launcher stores only the current server URL, a random launcher session token, and a separate random game access key. That small session record is protected with Windows DPAPI for the current Windows user in:

`%LOCALAPPDATA%\ProjectDoorango\auth-session.v1.dat`

The game access key is also written to `game/offserver.txt` because the Durango client reads its `account=` setting when it calls the existing game API. It is not the account ID or password. Keep `offserver.txt` private.

The launcher retrieves the account ID/email from `GET /auth/me` when it verifies a saved session; those values are not persisted in the local session file or launcher log.

## Character-save migration

On the first Register from a PC with an existing `account=` value in `offserver.txt`, the launcher submits that old key as `legacy_account_key`. The server adopts it as the account's stable owner key, so existing characters remain attached to the new registered account. After registration the launcher replaces the old local key with a new per-session game access key.

Do not delete or regenerate the old `account=` value before registering the account that should own those characters. A later login from another PC receives a different game key, but the server maps it to the same stable owner key.

Legacy saves are matched by their persisted `owner_key`, not by character name. If an older save has an owner key that is not the key submitted during first registration, it will intentionally remain hidden rather than being assigned to the first account that logs in. Do not enable `--adopt-orphans` on a public server to work around this.

For an explicitly confirmed legacy character migration, stop the server and preview the exact save files first:

```powershell
$db = ".\server\AppData-nx\auth\accounts.sqlite3"
$saves = ".\server\AppData-nx\offline\nx"
dotnet run --project .\tools\CharacterOwnerMigration\CharacterOwnerMigration.csproj -c Release -- $db $saves "account-id" 2 "ConfirmedCharacterName" --server-stopped --preview
```

Only after the preview lists the expected character(s), repeat the same command with `--apply` instead of `--preview`.

The utility checks that gateway/game ports 8190 and 8191 are free, validates the anchor slot and exact character name, refuses to transfer an owner key already registered to another account, and selects every save in the active cluster that shares the anchor's exact old owner key. Preview mode changes nothing. Apply mode creates a backup of every selected save before writing and changes only `owner_key`; inventory, entity identity, progression, pets, and personal-island data remain unchanged. Review the printed backup directory before restarting the server. Never run it against a backup directory or while the server is running.

New registrations without a legacy identity receive a fresh random stable owner key. A live game-session key cannot be reused as another account's legacy identity. Every character created through the authenticated game session is saved with that session's resolved account owner key, so subsequent accounts remain isolated.

## Launcher endpoints

- `POST /auth/register`: account ID, email, password, and optional legacy game key.
- `POST /auth/login`: account ID and password. Email is collected during registration but is not required when signing in.
- `GET /auth/me`: verifies the bearer session token and returns account ID/email.
- `POST /auth/logout`: revokes the launcher session and its associated game access key.

These routes are separate from the game's `POST /accounts` and `POST /sessions` routes. The latter now resolve the random game access key to the stable server-side owner key. Revoking a launcher session also makes that game access key unusable for new game sessions and account-list requests.

Sessions expire after 30 days. Each successful login creates a separate session, so logging out one device does not invalidate another device's session.

## Transport security

Plain HTTP is allowed only for loopback development/testing (for example, `http://127.0.0.1:8190`). Account registration, login, account-list requests, and game-session creation from remote clients require HTTPS.

For public hosting, put a TLS reverse proxy such as Caddy in front of the server's HTTP gateway on the same machine. Expose HTTPS publicly; restrict direct access to the backend HTTP gateway to localhost/the proxy. The proxy must pass the original `Host` and set `X-Forwarded-Host`, `X-Forwarded-Proto`, and `X-Forwarded-For`; Gateway trusts these forwarded origin headers only when the immediate TCP peer is loopback. This lets `/knock` return HTTPS asset URLs instead of leaking the backend HTTP origin. Configure the launcher gateway as the HTTPS URL so the Durango client also uses HTTPS for its gateway requests. The gameplay TCP port remains a separate service and must be exposed according to the server's network configuration.

Email verification and password-reset flows are not part of this first account-authentication implementation.

The Windows GitHub Actions workflow `account-auth-ci.yml` builds the server, regression project, WPF launcher, and guarded character-owner migration utility, then runs both regression suites.
