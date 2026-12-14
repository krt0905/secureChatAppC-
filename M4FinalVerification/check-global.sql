SELECT "Id", left(content, 40) AS content, created_at FROM messages WHERE conversation_id IS NULL AND sender_account_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%') ORDER BY "Id";
