-- Points every CounterPoint form that prints to the Epson receipt printer at the Receipt Guardian queue.
-- Run ONCE against the company database (SSMS or: sqlcmd -S . -E -d <CompanyDB> -i PointCounterPointAtGuardian.sql).
-- 1. Set @NewName to the name CounterPoint must use on EVERY machine it runs on
--    (the same style as today's entries, e.g. '\\192.168.2.10\Receipt Guardian').
-- 2. Check the "before" list, run, check the "after" list.
-- Undo: RevertCounterPointPrinters.sql
SET NOCOUNT ON;
DECLARE @NewName varchar(100) = '\\192.168.2.10\Receipt Guardian';

SELECT 'before' AS stage, PRTR_NAM, COUNT(*) AS forms FROM PS_FRM_GRP_FRM GROUP BY PRTR_NAM;

IF OBJECT_ID('dbo.RG_BAK_PS_FRM_GRP_FRM') IS NULL
    SELECT FRM_GRP_ID, SEQ_NO, PRTR_NAM, GETDATE() AS BACKED_UP INTO dbo.RG_BAK_PS_FRM_GRP_FRM FROM PS_FRM_GRP_FRM;

UPDATE PS_FRM_GRP_FRM SET PRTR_NAM = @NewName
 WHERE PRTR_NAM LIKE '%EPSON TM-T88%Receipt%';   -- TM-T88V, TM-T88VII, local or \\server\ names
PRINT CONCAT(@@ROWCOUNT, ' form(s) now print to ', @NewName);

SELECT 'after' AS stage, PRTR_NAM, COUNT(*) AS forms FROM PS_FRM_GRP_FRM GROUP BY PRTR_NAM;
