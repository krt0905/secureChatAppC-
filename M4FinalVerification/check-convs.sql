-- Check messages sent between m4final accounts and their conversation_id.
SELECT "Id", sender_account_id, conversation_id, left(content, 40) AS content, created_at
FROM messages
WHERE sender_account_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%')
ORDER BY "Id" DESC LIMIT 10;
