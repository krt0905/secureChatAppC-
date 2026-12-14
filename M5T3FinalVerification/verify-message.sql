-- Verify the private message from the E2E run was persisted
SELECT m."Id", a.username, m.content
FROM messages m
JOIN accounts a ON a."Id" = m.sender_account_id
WHERE m.content LIKE '%M5T3 final verification%'
ORDER BY m."Id" DESC LIMIT 1;
