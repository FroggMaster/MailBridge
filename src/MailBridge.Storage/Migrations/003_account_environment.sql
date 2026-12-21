-- Per-account environment variables, for example the provider password used to fill the sign-in form.
-- Values are stored encrypted with the instance's account secret key and are never returned by the API.

CREATE TABLE account_environment (
    account_id TEXT NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    name TEXT NOT NULL,
    value TEXT NOT NULL,
    updated_utc TEXT NOT NULL,
    PRIMARY KEY (account_id, name)
);
