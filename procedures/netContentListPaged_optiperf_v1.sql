/*
    netContentListPaged_optiperf_v1
    Replacement for Optimizely CMS 12 dbo.netContentListPaged (EPiServer.CMS 12.35, schema as
    shipped with EPiServer 12.24.x). Deployed ALONGSIDE the original; the shipped procedure is
    never altered. The rewrite shim redirects the call only while the original's body still
    hashes to the value recorded in approved-sql.json.

    What changes
      The original reads the batch from a table variable (@ContentItems). Under table
      variable deferred compilation the optimizer estimates it from the row count seen at
      FIRST compile and caches that plan, so a plan compiled for a small batch is reused for
      2,000-row batches. Here the batch is materialised once into #items, which carries
      statistics and recompiles when its row count changes materially. Every statement that
      read @ContentItems reads #items instead.

    What does not change
      Signature (the CMS caches derived parameters by name), result-set count, column names,
      column types, ORDER BY clauses and the two @@ROWCOUNT early returns.
      @ContentItems is still populated, because dbo.GetListPropertiesOverThreshold takes a
      ContentLanguageTable and cannot take a temp table. The function is evaluated once,
      exactly as the original's CTE evaluates it once, and its rows are materialised.

    Columns are nullable on purpose: ContentLanguageTable allows NULL, and an id that is not
    in tblContent leaves LanguageID NULL after the language UPDATE.
*/
CREATE OR ALTER PROCEDURE dbo.netContentListPaged_optiperf_v1
(
	@Ids IDTable READONLY,
	@Threshold INT = 0,
	@LanguageBranchID INT
)
AS
BEGIN
	SET NOCOUNT ON

	CREATE TABLE #items (ContentID int NULL, LanguageID int NULL);

	INSERT INTO #items(ContentID) SELECT ID FROM @Ids

	/* We need to know which languages exist */
	UPDATE #items SET
		LanguageID = CASE WHEN fkLanguageBranchID IS NULL THEN fkMasterLanguageBranchID ELSE fkLanguageBranchID END
	FROM #items AS P
	INNER JOIN tblContent ON tblContent.pkID = P.ContentID
	LEFT JOIN tblContentLanguage ON P.ContentID = tblContentLanguage.fkContentID AND tblContentLanguage.fkLanguageBranchID = @LanguageBranchID

	/* Get all languages for all items*/
	SELECT tblContentLanguage.fkContentID as PageLinkID, tblContent.fkContentTypeID as PageTypeID, tblContentLanguage.fkLanguageBranchID as PageLanguageBranchID
	FROM tblContentLanguage
	INNER JOIN #items on ContentID=tblContentLanguage.fkContentID
	INNER JOIN tblContent ON tblContent.pkID = tblContentLanguage.fkContentID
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
		CONVERT(NVARCHAR(38),tblContent.ContentGUID) AS PageGUID,
		ArchiveContentGUID AS PageArchiveLinkID,
		ContentAssetsID,
		ContentOwnerID,
		CONVERT(INT,Deleted) AS PageDeleted,
		DeletedBy AS PageDeletedBy,
		DeletedDate AS PageDeletedDate,
		fkMasterLanguageBranchID AS PageMasterLanguageBranchID,
		CreatorName
	FROM #items
	INNER JOIN tblContent ON ContentID=tblContent.pkID
	ORDER BY tblContent.pkID
	IF (@@ROWCOUNT = 0)
	BEGIN
		RETURN
	END

	/* The function takes a ContentLanguageTable, so it still needs the table variable.
	   Populated only now, after the early returns, exactly when the original would have
	   evaluated it. */
	DECLARE @ContentItems ContentLanguageTable
	INSERT INTO @ContentItems(ContentID, LanguageID) SELECT ContentID, LanguageID FROM #items

	CREATE TABLE #delayed (ContentID int NULL, Scope nvarchar(450) NULL);
	INSERT INTO #delayed(ContentID, Scope)
	SELECT ContentID, ScopeName FROM GetListPropertiesOverThreshold(@ContentItems, @Threshold)

	/* Get the properties */
	/* NOTE! The CASE:s for LongString and Guid uses the precomputed LongStringLength to avoid
	referencing LongString which may slow down the query */
	SELECT
		tblContentProperty.fkContentID AS PageLinkID,
		NULL AS PageLinkWorkID,
		tblPropertyDefinition.Name AS PropertyName,
		tblPropertyDefinition.pkID as PropertyDefinitionID,
		ScopeName,
		CONVERT(INT, Boolean) AS Boolean,
		Number AS IntNumber,
		FloatNumber,
		tblContentProperty.ContentType AS PageType,
		ContentLink,
		LinkGuid,
		Date AS DateValue,
		String,
		(CASE
			WHEN (@Threshold = 0) OR (COALESCE(LongStringLength, 2147483647) < @Threshold) THEN
				LongString
			ELSE
				NULL
		END) AS LongString,
		tblContentProperty.fkLanguageBranchID AS PageLanguageBranchID,
		(CASE
			WHEN (@Threshold = 0) OR (COALESCE(LongStringLength, 2147483647) < @Threshold) THEN
				NULL
			ELSE
				guid
		END) AS Guid,
		(CASE
			WHEN (ScopeName IS NOT NULL AND ListIndex IS NOT NULL AND ds.Scope IS NOT NULL) THEN
				ds.Scope
			ELSE
				NULL
		END) AS DelayedScope
	FROM #items AS P
	INNER JOIN tblContent ON tblContent.pkID=P.ContentID
	INNER JOIN tblContentProperty WITH (NOLOCK) ON tblContent.pkID=tblContentProperty.fkContentID --The join with tblContent ensures data integrity
	INNER JOIN tblPropertyDefinition ON tblPropertyDefinition.pkID=tblContentProperty.fkPropertyDefinitionID
	LEFT JOIN #delayed ds ON (P.ContentID = ds.ContentID AND tblContentProperty.ScopeName LIKE ds.Scope + '%')
	WHERE NOT tblPropertyDefinition.fkContentTypeID IS NULL AND
		(tblContentProperty.fkLanguageBranchID = P.LanguageID
	OR
		((tblContentProperty.BranchSpecificScope IS NULL AND tblPropertyDefinition.LanguageSpecific < 3) OR tblContentProperty.BranchSpecificScope = 0))
	AND (ScopeName is NULL OR ListIndex IS NULL OR ListIndex = 0 OR ds.Scope IS NULL)
	ORDER BY tblContent.pkID;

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
