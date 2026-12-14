SELECT a.username, a."Id" FROM public.accounts a
LEFT JOIN public.user_profiles p ON p.user_id = a."Id"
WHERE p.user_id IS NULL ORDER BY a."Id" DESC LIMIT 5;
SELECT COUNT(*) FROM public.accounts;
