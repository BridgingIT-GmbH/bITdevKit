-- Run once per log table before enabling the additional Serilog sink columns.
-- Supply the existing schema, for example N'operations'.
SET XACT_ABORT ON;
DECLARE @schema sysname = NULL;
DECLARE @table nvarchar(517) = QUOTENAME(@schema) + N'.[__Logging_LogEntries]';
DECLARE @id int = OBJECT_ID(@table, N'U');
IF @schema IS NULL OR @id IS NULL THROW 50001, 'Specify an existing log schema.', 1;

BEGIN TRANSACTION;
IF EXISTS (
    SELECT 1 FROM sys.columns WHERE object_id = @id AND name IN ('NodeId','RunId')
    AND (is_nullable <> 1 OR is_computed = 1 OR ISNULL(collation_name,'') <> 'Latin1_General_100_BIN2'
        OR (name = 'NodeId' AND (TYPE_NAME(user_type_id) <> 'nvarchar' OR max_length <> 256))
        OR (name = 'RunId' AND (TYPE_NAME(user_type_id) <> 'char' OR max_length <> 32)))
) THROW 50002, 'Existing log identity column is incompatible.', 1;

IF COL_LENGTH(@table, 'NodeId') IS NULL
    EXEC(N'ALTER TABLE ' + @table + N' ADD NodeId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL');
IF COL_LENGTH(@table, 'RunId') IS NULL
    EXEC(N'ALTER TABLE ' + @table + N' ADD RunId char(32) COLLATE Latin1_General_100_BIN2 NULL');

IF EXISTS (
    SELECT 1 FROM sys.indexes i
    CROSS APPLY (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY k.key_ordinal) AS cols
        FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id
        WHERE k.object_id=@id AND k.index_id=i.index_id AND k.key_ordinal>0) keyspec
    WHERE i.object_id=@id AND i.name IN ('IX_Logging_LogEntries_Node_Time_Id','IX_Logging_LogEntries_Node_Run_Time_Id')
    AND (i.is_disabled=1 OR i.has_filter=1 OR i.is_unique=1 OR ISNULL(keyspec.cols,'') <>
        CASE i.name WHEN 'IX_Logging_LogEntries_Node_Time_Id' THEN 'NodeId,TimeStamp,Id' ELSE 'NodeId,RunId,TimeStamp,Id' END)
) THROW 50003, 'Existing log identity index is incompatible.', 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=@id AND name='IX_Logging_LogEntries_Node_Time_Id')
    EXEC(N'CREATE INDEX IX_Logging_LogEntries_Node_Time_Id ON ' + @table + N' (NodeId,TimeStamp,Id)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=@id AND name='IX_Logging_LogEntries_Node_Run_Time_Id')
    EXEC(N'CREATE INDEX IX_Logging_LogEntries_Node_Run_Time_Id ON ' + @table + N' (NodeId,RunId,TimeStamp,Id)');
COMMIT;
