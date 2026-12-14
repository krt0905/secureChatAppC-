SELECT a.username, p.display_name FROM public.accounts a
JOIN public.user_profiles p ON p.user_id = a."Id"
WHERE a.username LIKE 'uprof_%' ORDER BY a."Id" DESC LIMIT 3;
