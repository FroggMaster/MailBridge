-- The value of a pending local change that the provider has accepted and is expected to echo back.
-- While a pending value is awaiting its echo, a provider listing that reports the same value clears
-- the pending marker. Once a value has been accepted, a later listing that reports a different value
-- is a newer provider state and replaces the stale pending value instead of being ignored forever.

ALTER TABLE messages ADD COLUMN pushed_read INTEGER NULL CHECK (pushed_read IS NULL OR pushed_read IN (0, 1));
ALTER TABLE messages ADD COLUMN pushed_flagged INTEGER NULL CHECK (pushed_flagged IS NULL OR pushed_flagged IN (0, 1));
