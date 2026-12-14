SELECT username, display_name FROM public.user_profiles p
JOIN public.accounts a ON a."Id" = p.user_id
WHERE a.username IN ('m3t1_user','itest_user','m2t2_seed_a')
ORDER BY a.username;
