-- Verify M5-T3 E2E invitation state
SELECT gjr."Id" AS inv_id, c.name, a_t.username AS target, a_r.username AS inviter, gjr.status, gjr.reviewed_by, gjr.share_all_history
FROM group_join_requests gjr
JOIN conversations c ON c."Id" = gjr.conversation_id
JOIN accounts a_t ON a_t."Id" = gjr.target_user_id
JOIN accounts a_r ON a_r."Id" = gjr.requested_by
WHERE c.name = 'M5T3 Verify Group'
ORDER BY gjr."Id";
