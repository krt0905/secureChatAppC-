-- Verify M5-T3 E2E group state
SELECT c."Id" AS conv_id, c.name, a.username, cm.role, cm.left_at, cm.history_access_from
FROM conversations c
JOIN conversation_members cm ON cm.conversation_id = c."Id"
JOIN accounts a ON a."Id" = cm.account_id
WHERE c.name = 'M5T3 Verify Group' AND c.deleted_at IS NULL;
