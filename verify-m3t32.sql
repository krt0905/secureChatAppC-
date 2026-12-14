SELECT 'accounts' t, COUNT(*) FROM public.accounts
UNION ALL SELECT 'profiles', COUNT(*) FROM public.user_profiles
UNION ALL SELECT 'settings', COUNT(*) FROM public.user_settings
UNION ALL SELECT 'missing_profile', COUNT(*) FROM public.accounts a WHERE NOT EXISTS (SELECT 1 FROM public.user_profiles p WHERE p.user_id = a."Id")
UNION ALL SELECT 'missing_settings', COUNT(*) FROM public.accounts a WHERE NOT EXISTS (SELECT 1 FROM public.user_settings s WHERE s.user_id = a."Id")
UNION ALL SELECT 'backfill_migration_rows', COUNT(*) FROM public."__EFMigrationsHistory" WHERE "MigrationId" = '20261206090000_BackfillUserProfilesAndSettings';
