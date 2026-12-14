-- Verify M5-T3 E2E final approval state (membership + history_access_from)
SELECT gjr."Id" AS inv_id, gjr.status, gjr.reviewed_by, a_r.username AS reviewer, gjr.share_all_history
FROM group_join_requests gjr
JOIN accounts a_r ON a_r."Id" = gjr.reviewed_by
WHERE gjr."Id" = 3506;

SELECT a.username, cm.role, cm.joined_at, cm.left_at, cm.history_access_from,
       (SELECT c.created_at FROM conversations c WHERE c."Id" = cm.conversation_id) AS group_created_at,
       (cm.history_access_from = (SELECT c.created_at FROM conversations c WHERE c."Id" = cm.conversation_id)) AS haf_is_created_at
FROM conversation_members cm
JOIN accounts a ON a."Id" = cm.account_id
WHERE cm.conversation_id = 7535
ORDER BY a.username;
