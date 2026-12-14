SELECT indexname FROM pg_indexes WHERE tablename='attachments' ORDER BY indexname; SELECT conname, contype FROM pg_constraint WHERE conrelid='public.attachments'::regclass ORDER BY conname;
