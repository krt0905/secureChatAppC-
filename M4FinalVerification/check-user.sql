SELECT 'Passw0rd!M4final' AS candidate, CASE WHEN EXISTS (SELECT 1 FROM accounts WHERE username='m4final_a' AND password_hash = decode('','hex')) THEN 'MATCH' ELSE 'no' END AS result;
