INSERT INTO public.user_profiles (user_id, display_name, avatar_path, bio, updated_at)
SELECT a."Id", a.username, NULL, NULL, NOW()
FROM public.accounts a
WHERE NOT EXISTS (SELECT 1 FROM public.user_profiles p WHERE p.user_id = a."Id");

INSERT INTO public.user_settings
    (user_id, notifications_enabled, show_online_status, show_read_receipts, friend_request_visibility, updated_at)
SELECT a."Id", TRUE, TRUE, TRUE, 'EVERYONE', NOW()
FROM public.accounts a
WHERE NOT EXISTS (SELECT 1 FROM public.user_settings s WHERE s.user_id = a."Id");

SELECT
  (SELECT COUNT(*) FROM user_profiles) AS profiles,
  (SELECT COUNT(*) FROM user_settings) AS settings;
