-- M5-T3 final verification: security invariants on the E2E data
-- 1. No duplicate active memberships (UX_conversation_members_active)
--    and max 50 active members per group.
SELECT cm.conversation_id, COUNT(*) AS active_members,
       COUNT(DISTINCT cm.account_id) AS distinct_accounts
FROM conversation_members cm
WHERE cm.conversation_id = 7535 AND cm.left_at IS NULL
GROUP BY cm.conversation_id;

-- 2. Every APPROVED/REJECTED invitation has reviewer metadata;
--    every WAITING_APPROVAL/INVITED/DECLINED has none
--    (CK_group_join_requests_review).
SELECT gjr."Id", gjr.status,
       (gjr.reviewed_by IS NOT NULL) AS has_reviewer,
       (gjr.reviewed_at IS NOT NULL) AS has_reviewed_at
FROM group_join_requests gjr
WHERE gjr.conversation_id = 7535
ORDER BY gjr."Id";

-- 3. No membership exists for any non-APPROVED invitation target
--    that wasn't approved (dave must have none).
SELECT a.username, cm.role
FROM conversation_members cm
JOIN accounts a ON a."Id" = cm.account_id
WHERE cm.conversation_id = 7535
ORDER BY a.username;
