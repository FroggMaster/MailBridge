-- The provider's own message counts per folder, so the dashboard can show how much of a folder is still
-- to synchronise. A NULL count means the provider did not report one.

ALTER TABLE folders ADD COLUMN total_messages INTEGER NULL;
ALTER TABLE folders ADD COLUMN unread_messages INTEGER NULL;
