-- Seed a fresh WAITING_APPROVAL invitation for a NEW user (dave) so
-- the second admin can exercise a clean reject (test 17).
INSERT INTO accounts (username, normalized_username, password_hash, password_salt, password_iterations, created_at)
VALUES ('m5t3fv_dave', 'M5T3FV_DAVE', decode('010203','hex'), decode('040506','hex'), 600000, NOW())
RETURNING "Id";

INSERT INTO group_join_requests (conversation_id, target_user_id, requested_by, status, created_at)
VALUES (7535, (SELECT "Id" FROM accounts WHERE username = 'm5t3fv_dave'),
        (SELECT "Id" FROM accounts WHERE username = 'm5t3fv_admin'),
        'WAITING_APPROVAL', NOW())
RETURNING "Id";
