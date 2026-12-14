-- Inspect actual column names on messages table.
SELECT table_name, column_name FROM information_schema.columns
WHERE table_name IN ('friendships','conversations','conversation_members','blocked_users','friend_requests','user_profiles')
ORDER BY table_name, ordinal_position;
