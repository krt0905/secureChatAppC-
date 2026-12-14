-- Security check: C (not a member/admin) attempts to approve
-- invitation 3507 via the repository-level authorization path.
-- This is verified by the automated suite (NotAdmin tests); here we
-- verify the DB state that makes it impossible: C has no membership
-- row in conversation 7535.
SELECT a.username, cm.role
FROM accounts a
LEFT JOIN conversation_members cm ON cm.account_id = a."Id" AND cm.conversation_id = 7535
WHERE a.username IN ('m5t3fv_admin', 'm5t3fv_bob', 'm5t3fv_carol')
ORDER BY a.username;
