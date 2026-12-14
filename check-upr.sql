SELECT a.username, p.display_name FROM public.accounts a
JOIN public.user_profiles p ON p.user_id = a."Id"
WHERE a.username LIKE 'upr_%' ORDER BY a.username DESC LIMIT 3;
