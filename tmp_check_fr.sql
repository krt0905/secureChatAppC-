SELECT f.user_id_1, a1.username AS u1, a2.username AS u2
FROM friendships f
JOIN accounts a1 ON a1."Id" = f.user_id_1
JOIN accounts a2 ON a2."Id" = f.user_id_2
WHERE a1.username LIKE 'm4final%' OR a2.username LIKE 'm4final%';
