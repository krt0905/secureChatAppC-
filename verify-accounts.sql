SELECT p.user_id,
       a.username,
       p.display_name,
       p.avatar_path
FROM user_profiles p
JOIN accounts a ON a."Id" = p.user_id
WHERE a.username LIKE 'smoke_t4%'
ORDER BY p.user_id;
