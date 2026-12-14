-- Cleanup of orphan user_profiles/user_settings rows for synthetic
-- ITEST_ accounts left by earlier test runs (before the FK existed).
-- Only touches rows whose account has no messages.
DELETE FROM user_profiles p
USING accounts a
WHERE p.user_id = a."Id"
  AND a.normalized_username LIKE 'ITEST_%'
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.sender_account_id = a."Id");

DELETE FROM user_settings s
USING accounts a
WHERE s.user_id = a."Id"
  AND a.normalized_username LIKE 'ITEST_%'
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.sender_account_id = a."Id");

DELETE FROM accounts a
WHERE a.normalized_username LIKE 'ITEST_%'
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.sender_account_id = a."Id");

SELECT 'profiles' AS t, COUNT(*) FROM user_profiles
UNION ALL
SELECT 'settings', COUNT(*) FROM user_settings;

