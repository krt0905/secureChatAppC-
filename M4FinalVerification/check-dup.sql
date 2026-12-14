-- Count PRIVATE conversations between the two m4final accounts (duplicate check).
SELECT COUNT(*) AS private_conv_count
FROM conversations c
WHERE c.type = 'PRIVATE'
  AND c."Id" IN (
    SELECT conversation_id FROM conversation_members
    WHERE account_id = (SELECT "Id" FROM accounts WHERE username = 'm4final_a'))
  AND c."Id" IN (
    SELECT conversation_id FROM conversation_members
    WHERE account_id = (SELECT "Id" FROM accounts WHERE username = 'm4final_b'));
