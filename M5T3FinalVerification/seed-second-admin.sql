-- Make carol a second ADMIN of group 7535 (role-change API is out of
-- M5-T3 scope; seeded directly to verify multiple-admin equality).
INSERT INTO conversation_members (conversation_id, account_id, role, joined_at, left_at)
VALUES (7535, (SELECT "Id" FROM accounts WHERE username = 'm5t3fv_carol'),
        'ADMIN', NOW(), NULL);
