SELECT a.username, p.display_name FROM public.accounts a
JOIN public.user_profiles p ON p.user_id = a."Id"
WHERE a.username = 'm3t3_smoke_a';
