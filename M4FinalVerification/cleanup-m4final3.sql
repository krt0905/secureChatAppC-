-- FK-safe cleanup of stale M4 final-verification accounts (test DB only).
-- accounts.Id and messages.Id are quoted PascalCase; other columns snake_case.
DELETE FROM friend_requests WHERE sender_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%')
   OR receiver_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%');
DELETE FROM friendships WHERE user_id_1 IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%')
   OR user_id_2 IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%');
DELETE FROM blocked_users WHERE blocker_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%')
   OR blocked_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%');
DELETE FROM user_profiles WHERE user_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%');
DELETE FROM user_settings WHERE user_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%');
DELETE FROM messages WHERE sender_account_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%');
DELETE FROM conversation_members WHERE account_id IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%');
DELETE FROM conversations WHERE created_by IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%')
   AND type = 'PRIVATE'
   AND NOT EXISTS (SELECT 1 FROM conversation_members cm WHERE cm.conversation_id = conversations."Id" AND cm.account_id NOT IN (SELECT "Id" FROM accounts WHERE username LIKE 'm4final%'));
DELETE FROM accounts WHERE username LIKE 'm4final%';
SELECT username FROM accounts WHERE username LIKE 'm4final%';
