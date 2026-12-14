SELECT 'smoke_a' u, (SELECT COUNT(*) FROM public.accounts WHERE username='smoke_a') a,
       (SELECT COUNT(*) FROM public.accounts WHERE username='smoke_b') b;
