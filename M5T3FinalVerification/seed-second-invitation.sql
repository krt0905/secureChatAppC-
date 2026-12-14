-- Seed a second WAITING_APPROVAL invitation for bob (the first is
-- APPROVED so the partial unique index no longer blocks) to test
-- duplicate/already-member approval rejection.
INSERT INTO group_join_requests (conversation_id, target_user_id, requested_by, status, created_at)
VALUES (7535, (SELECT "Id" FROM accounts WHERE username = 'm5t3fv_bob'),
        (SELECT "Id" FROM accounts WHERE username = 'm5t3fv_admin'),
        'WAITING_APPROVAL', NOW())
RETURNING "Id";
