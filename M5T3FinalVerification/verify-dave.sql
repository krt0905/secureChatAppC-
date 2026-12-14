-- Verify dave has NO membership (rejected invitation creates none)
SELECT a.username, cm.role
FROM conversation_members cm
JOIN accounts a ON a."Id" = cm.account_id
WHERE a.username = 'm5t3fv_dave';
