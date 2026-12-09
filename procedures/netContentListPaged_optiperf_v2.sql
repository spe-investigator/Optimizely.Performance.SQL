/*
    netContentListPaged_optiperf_v2
    Replacement for Optimizely CMS 12 dbo.netContentListPaged (EPiServer.CMS 12.35, schema as
    shipped with EPiServer 12.24.x). Deployed ALONGSIDE the original, which is never altered.
    The shim redirects only while the original's body AND dbo.GetListPropertiesOverThreshold's
    body still hash to the values recorded in approved-sql.json.

    Builds on v1 (the batch lives in a temp table, not a table variable; see v1) and removes
    repeated work:

      tblContentProperty  one pass, into #props, shared by the helper test and the property
                          result set. The original reads it twice (helper, then output).

      tblContent          one pass, into #items, carrying the columns the page-data result set
                          returns. The original seeks it again for the language update, the
                          language list, the page data and the properties.
      GetListPropertiesOverThreshold
                          called only when #props holds a row its INSERT could select
                          (ListIndex set, LongStringLength over @Threshold, language match).
                          When no such row exists the function returns no rows, so skipping it
                          cannot change any output. The test is a superset of the function's
                          predicate: a doubtful row calls the function exactly as v1 does.

    Unchanged: signature, result-set count, column names and types, values, ORDER BY keys and
    the two @@ROWCOUNT early returns. Rows that tie on an ORDER BY key may come back in a
    different order, as they may between two runs of the original.
*/
CREATE OR ALTER PROCEDURE dbo.netContentListPaged_optiperf_v2
(
	@Ids IDTable READONLY,
	@Threshold INT = 0,
	@LanguageBranchID INT
)
AS
BEGIN
	SET NOCOUNT ON

	/* #items is created explicitly rather than with SELECT ... INTO, which measured about three
	   times the reads for the same rows. String columns take the database collation, not tempdb's.

	   One pass over tblContent. LanguageID follows the original's UPDATE: the requested
	   branch if the item has it, else its master branch, and NULL for an id that is not in
	   tblContent (ContentPK NULL marks those; every later inner join to tblContent drops them). */
	CREATE TABLE #items (
		ContentID int NULL, LanguageID int NULL, ContentPK int NULL,
		fkParentID int NULL, fkContentTypeID int NULL, VisibleInMenu bit NULL, ChildOrderRule int NULL,
		PeerOrder int NULL, ContentGUID uniqueidentifier NULL, ArchiveContentGUID uniqueidentifier NULL,
		ContentAssetsID uniqueidentifier NULL, ContentOwnerID uniqueidentifier NULL, Deleted bit NULL,
		DeletedBy nvarchar(255) COLLATE DATABASE_DEFAULT NULL, DeletedDate datetime NULL,
		fkMasterLanguageBranchID int NULL, CreatorName nvarchar(255) COLLATE DATABASE_DEFAULT NULL);

	/* The ids go to a temp table first: a join that reads @Ids directly is compiled for the
	   row count of the first call (table variable deferred compilation), which is the v1 problem. */
	CREATE TABLE #ids (ID int NULL);
	INSERT INTO #ids(ID) SELECT ID FROM @Ids

	INSERT INTO #items
	SELECT
		I.ID AS ContentID,
		CASE WHEN C.pkID IS NULL THEN NULL
			WHEN L.fkLanguageBranchID IS NULL THEN C.fkMasterLanguageBranchID
			ELSE L.fkLanguageBranchID END AS LanguageID,
		C.pkID AS ContentPK,
		C.fkParentID, C.fkContentTypeID, C.VisibleInMenu, C.ChildOrderRule, C.PeerOrder,
		C.ContentGUID, C.ArchiveContentGUID, C.ContentAssetsID, C.ContentOwnerID,
		C.Deleted, C.DeletedBy, C.DeletedDate, C.fkMasterLanguageBranchID, C.CreatorName
	FROM #ids AS I
	LEFT JOIN tblContent AS C ON C.pkID = I.ID
	LEFT JOIN tblContentLanguage AS L ON L.fkContentID = I.ID AND L.fkLanguageBranchID = @LanguageBranchID

	/* Get all languages for all items*/
	SELECT tblContentLanguage.fkContentID as PageLinkID, #items.fkContentTypeID as PageTypeID, tblContentLanguage.fkLanguageBranchID as PageLanguageBranchID
	FROM tblContentLanguage
	INNER JOIN #items on ContentID=tblContentLanguage.fkContentID
	WHERE #items.ContentPK IS NOT NULL
	ORDER BY tblContentLanguage.fkContentID

	/* Get all language versions that is requested (including master) */
	SELECT
		L.Status AS PageWorkStatus,
		L.fkContentID AS PageLinkID,
		NULL AS PageLinkWorkID,
		CASE AutomaticLink
			WHEN 1 THEN
				(CASE
					WHEN L.ContentLinkGUID IS NULL THEN 0	/* EPnLinkNormal */
					WHEN L.FetchData=1 THEN 4				/* EPnLinkFetchdata */
					ELSE 1								/* EPnLinkShortcut */
				END)
			ELSE
				(CASE
					WHEN L.LinkURL=N'#' THEN 3				/* EPnLinkInactive */
					ELSE 2								/* EPnLinkExternal */
				END)
		END AS PageShortcutType,
		L.ExternalURL AS PageExternalURL,
		L.ContentLinkGUID AS PageShortcutLinkID,
		L.Name AS PageName,
		L.URLSegment AS PageURLSegment,
		L.LinkURL AS PageLinkURL,
		L.BlobUri,
		L.ThumbnailUri,
		L.Created AS PageCreated,
		L.Changed AS PageChanged,
		L.Saved AS PageSaved,
		L.StartPublish AS PageStartPublish,
		L.StopPublish AS PageStopPublish,
		CASE WHEN L.Status = 4 THEN CAST(0 AS BIT) ELSE CAST(1 AS BIT) END AS PagePendingPublish,
		L.CreatorName AS PageCreatedBy,
		L.ChangedByName AS PageChangedBy,
		L.fkFrameID AS PageTargetFrame,
		0 AS PageChangedOnPublish,
		0 AS PageDelayedPublish,
		L.fkLanguageBranchID AS PageLanguageBranchID,
		L.DelayPublishUntil AS PageDelayPublishUntil
	FROM #items AS P
	INNER JOIN tblContentLanguage AS L ON ContentID=L.fkContentID
	WHERE L.fkLanguageBranchID = P.LanguageID
	ORDER BY L.fkContentID
	IF (@@ROWCOUNT = 0)
	BEGIN
		RETURN
	END

	/* Get data for page */
	SELECT
		ContentID AS PageLinkID,
		NULL AS PageLinkWorkID,
		fkParentID  AS PageParentLinkID,
		fkContentTypeID AS PageTypeID,
		NULL AS PageTypeName,
		CONVERT(INT,VisibleInMenu) AS PageVisibleInMenu,
		ChildOrderRule AS PageChildOrderRule,
		0 AS PagePeerOrderRule,	-- No longer used
		PeerOrder AS PagePeerOrder,
		CONVERT(NVARCHAR(38),ContentGUID) AS PageGUID,
		ArchiveContentGUID AS PageArchiveLinkID,
		ContentAssetsID,
		ContentOwnerID,
		CONVERT(INT,Deleted) AS PageDeleted,
		DeletedBy AS PageDeletedBy,
		DeletedDate AS PageDeletedDate,
		fkMasterLanguageBranchID AS PageMasterLanguageBranchID,
		CreatorName
	FROM #items
	WHERE ContentPK IS NOT NULL
	ORDER BY ContentPK
	IF (@@ROWCOUNT = 0)
	BEGIN
		RETURN
	END

	/* One pass over tblContentProperty. Keeps every row either consumer below can use:
	   the function's (language match or BranchSpecificScope = 0) and the property result
	   set's (language match, BranchSpecificScope NULL or 0). Long strings at or above
	   @Threshold are dropped at copy time, exactly as the original drops them on output. */
	CREATE TABLE #props (
		ContentID int NULL, LanguageID int NULL, fkPropertyDefinitionID int NOT NULL,
		ScopeName nvarchar(450) COLLATE DATABASE_DEFAULT NULL, Boolean bit NOT NULL, Number int NULL,
		FloatNumber float NULL, ContentType int NULL, ContentLink int NULL, LinkGuid uniqueidentifier NULL,
		Date datetime NULL, String nvarchar(450) COLLATE DATABASE_DEFAULT NULL,
		LongString nvarchar(max) COLLATE DATABASE_DEFAULT NULL, LongStringLength int NULL,
		fkLanguageBranchID int NOT NULL, guid uniqueidentifier NOT NULL, ListIndex int NULL,
		BranchSpecificScope bit NULL);

	INSERT INTO #props
	SELECT
		P.ContentID, P.LanguageID, prop.fkPropertyDefinitionID, prop.ScopeName, prop.Boolean,
		prop.Number, prop.FloatNumber, prop.ContentType, prop.ContentLink, prop.LinkGuid,
		prop.Date, prop.String,
		(CASE
			WHEN (@Threshold = 0) OR (COALESCE(prop.LongStringLength, 2147483647) < @Threshold) THEN
				prop.LongString
			ELSE
				NULL
		END) AS LongString,
		prop.LongStringLength, prop.fkLanguageBranchID, prop.guid, prop.ListIndex, prop.BranchSpecificScope
	FROM #items AS P
	INNER JOIN tblContentProperty AS prop WITH (NOLOCK) ON prop.fkContentID = P.ContentID
	WHERE P.ContentPK IS NOT NULL
		AND (prop.fkLanguageBranchID = P.LanguageID OR prop.BranchSpecificScope IS NULL OR prop.BranchSpecificScope = 0)

	CREATE TABLE #delayed (ContentID int NULL, Scope nvarchar(450) NULL);

	/* GetListPropertiesOverThreshold can only return rows built from a row its INSERT selects.
	   This is that predicate over #props (a superset: no tblPropertyDefinition join). When no
	   such row exists the function returns nothing, so it is not called. */
	IF EXISTS (
		SELECT 1 FROM #props
		WHERE ListIndex IS NOT NULL
			AND COALESCE(LongStringLength, 0) > @Threshold
			AND (fkLanguageBranchID = LanguageID OR BranchSpecificScope = 0))
	BEGIN
		/* The function takes a ContentLanguageTable, so it still needs the table variable. */
		DECLARE @ContentItems ContentLanguageTable
		INSERT INTO @ContentItems(ContentID, LanguageID) SELECT ContentID, LanguageID FROM #items

		INSERT INTO #delayed(ContentID, Scope)
		SELECT ContentID, ScopeName FROM GetListPropertiesOverThreshold(@ContentItems, @Threshold)
	END

	/* Get the properties */
	SELECT
		pr.ContentID AS PageLinkID,
		NULL AS PageLinkWorkID,
		tblPropertyDefinition.Name AS PropertyName,
		tblPropertyDefinition.pkID as PropertyDefinitionID,
		pr.ScopeName,
		CONVERT(INT, pr.Boolean) AS Boolean,
		pr.Number AS IntNumber,
		pr.FloatNumber,
		pr.ContentType AS PageType,
		pr.ContentLink,
		pr.LinkGuid,
		pr.Date AS DateValue,
		pr.String,
		pr.LongString,
		pr.fkLanguageBranchID AS PageLanguageBranchID,
		(CASE
			WHEN (@Threshold = 0) OR (COALESCE(pr.LongStringLength, 2147483647) < @Threshold) THEN
				NULL
			ELSE
				pr.guid
		END) AS Guid,
		(CASE
			WHEN (pr.ScopeName IS NOT NULL AND pr.ListIndex IS NOT NULL AND ds.Scope IS NOT NULL) THEN
				ds.Scope
			ELSE
				NULL
		END) AS DelayedScope
	FROM #props AS pr
	INNER JOIN tblPropertyDefinition ON tblPropertyDefinition.pkID=pr.fkPropertyDefinitionID
	LEFT JOIN #delayed ds ON (pr.ContentID = ds.ContentID AND pr.ScopeName LIKE ds.Scope + '%')
	WHERE NOT tblPropertyDefinition.fkContentTypeID IS NULL AND
		(pr.fkLanguageBranchID = pr.LanguageID
	OR
		((pr.BranchSpecificScope IS NULL AND tblPropertyDefinition.LanguageSpecific < 3) OR pr.BranchSpecificScope = 0))
	AND (pr.ScopeName is NULL OR pr.ListIndex IS NULL OR pr.ListIndex = 0 OR ds.Scope IS NULL)
	ORDER BY pr.ContentID;

	/*Get category information*/
	SELECT
		fkContentID AS PageLinkID,
		NULL AS PageLinkWorkID,
		fkCategoryID,
		CategoryType
	FROM tblContentCategory
	INNER JOIN #items ON ContentID=tblContentCategory.fkContentID
	WHERE CategoryType=0
	ORDER BY fkContentID,fkCategoryID

	/* Get access information */
	SELECT
		fkContentID AS PageLinkID,
		NULL AS PageLinkWorkID,
		tblContentAccess.Name,
		IsRole,
		AccessMask
	FROM
		#items
	INNER JOIN
	    tblContentAccess ON ContentID=tblContentAccess.fkContentID
	ORDER BY
		fkContentID
END
