-- Restores the CounterPoint form printers saved by PointCounterPointAtGuardian.sql.
SET NOCOUNT ON;
UPDATE f SET f.PRTR_NAM = b.PRTR_NAM
  FROM PS_FRM_GRP_FRM f JOIN dbo.RG_BAK_PS_FRM_GRP_FRM b ON b.FRM_GRP_ID = f.FRM_GRP_ID AND b.SEQ_NO = f.SEQ_NO;
PRINT CONCAT(@@ROWCOUNT, ' form(s) restored');
SELECT PRTR_NAM, COUNT(*) AS forms FROM PS_FRM_GRP_FRM GROUP BY PRTR_NAM;
