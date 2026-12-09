SET NOCOUNT ON
/*
    /// <summary>
    /// Most recently created page will be first in list
    /// </summary>
    CreatedDescending = 1,
    /// <summary>
    /// Oldest created page will be first in list
    /// </summary>
    CreatedAscending = 2,
    /// <summary>
    /// Sorted alphabetical on name
    /// </summary>
    Alphabetical = 3,
    /// <summary>
    /// Sorted on page index
    /// </summary>
    Index = 4,
    /// <summary>
    /// Most recently changed page will be first in list
    /// </summary>
    ChangedDescending = 5,
    /// <summary>
    /// Sort on ranking, only supported by special controls
    /// </summary>
    Rank = 6,
    /// <summary>
    /// Oldest published page will be first in list
    /// </summary>
    PublishedAscending = 7,
    /// <summary>
    /// Most recently published page will be first in list
    /// </summary>
    PublishedDescending = 8
*/

SELECT @ChildOrderRule = ChildOrderRule FROM tblContent WHERE pkID=@ParentID

-- optiperf OPT-0002: three tiers by child count, so each tier's plans are compiled for folders
-- of its own size rather than for whichever folder was listed first.
--   <= 250     shipped SQL, each statement hinted OPTIMIZE FOR (@ParentID = 0) (seek plans)
--   <= 10000   shipped SQL verbatim
--   >  10000   shipped SQL against a temp table of the parent's children (10000 is the
--              shipped "large folder" boundary)
DECLARE @optiperfChildCount INT = (SELECT COUNT(*) FROM tblContent WHERE fkParentID = @ParentID)
IF (@optiperfChildCount <= 250)
BEGIN

    IF (@ChildOrderRule = 4)
    BEGIN
        SELECT
            pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
        FROM
            tblContent
        WHERE
            fkParentID=@ParentID
        ORDER BY
            PeerOrder ASC
        OPTION (OPTIMIZE FOR (@ParentID = 0))
    END
    ELSE
    BEGIN
        DECLARE @optiperfSmallLanguageBranchID INT = -1
        SELECT @optiperfSmallLanguageBranchID = pkID FROM tblLanguageBranch WHERE LOWER(LanguageID)=LOWER(@LanguageID)
        DECLARE @optiperfSmallIsLargeFolder INT
        SET @optiperfSmallIsLargeFolder = (SELECT CASE WHEN COUNT(*) > 10000 THEN 1 ELSE 0 END FROM tblContent WHERE fkParentID = @ParentID)

        IF (@optiperfSmallLanguageBranchID = -1 OR @LanguageID = '')
            BEGIN
            --Special treatment for large folders when sorting by name, forcing index usage to avoid clustered index scans
            IF (@optiperfSmallIsLargeFolder = 1 AND @ChildOrderRule = 3)
            BEGIN
                SELECT
                    pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                FROM
                    tblContent AS P
                INNER JOIN
                    tblContentLanguage AS PL WITH (INDEX(IDX_tblContentLanguage_Name))                
                    ON PL.fkContentID = P.pkID
                WHERE
                    P.fkParentID = @ParentID AND P.fkMasterLanguageBranchID = PL.fkLanguageBranchID
                ORDER BY Name
            END
            ELSE 
                BEGIN
                    SELECT
                        pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                    FROM
                        tblContent AS P
                    INNER JOIN
                        tblContentLanguage AS PL ON PL.fkContentID = P.pkID
                    WHERE
                        P.fkParentID = @ParentID AND P.fkMasterLanguageBranchID = PL.fkLanguageBranchID
                    ORDER BY
                        CASE
                            WHEN @ChildOrderRule = 1 THEN PL.Created
                        END DESC,
                        CASE
                            WHEN @ChildOrderRule = 1 THEN pkID
                        END DESC,
                        CASE
                            WHEN @ChildOrderRule = 2 THEN PL.Created
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 2 THEN pkID
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 3 THEN PL.Name
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 5 THEN Changed
                        END DESC,

                        CASE
                            WHEN @ChildOrderRule = 7 THEN StartPublish
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 8 THEN StartPublish
                        END DESC
                    OPTION (OPTIMIZE FOR (@ParentID = 0))
                END
            END
        ELSE
        BEGIN
            IF (@ChildOrderRule = 7 OR @ChildOrderRule = 8)
            BEGIN
                SELECT pkID AS ContentLinkID, ContentType, fkContentTypeID AS ContentTypeID, IsLeafNode
                FROM tblContent AS P
                         LEFT JOIN
                     tblContentLanguage AS PL ON PL.fkContentID = P.pkID AND PL.fkLanguageBranchID = @optiperfSmallLanguageBranchID
                         LEFT JOIN
                     tblContentLanguage AS PL2 ON PL2.fkContentID = P.pkID AND PL2.fkLanguageBranchID = P.fkMasterLanguageBranchID
                WHERE P.fkParentID = @ParentID
                ORDER BY
                    CASE WHEN @ChildOrderRule = 7 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END,
                    CASE WHEN @ChildOrderRule = 8 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END DESC
                OPTION (OPTIMIZE FOR (@ParentID = 0))
            END
            ELSE
            BEGIN
                SELECT
                    pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                FROM
                    tblContent AS P
                LEFT JOIN
                    tblContentLanguage AS PL ON PL.fkContentID = P.pkID AND PL.fkLanguageBranchID = @optiperfSmallLanguageBranchID
                LEFT JOIN
    	            tblContentLanguage AS PL2 ON PL2.fkContentID = P.pkID AND PL2.fkLanguageBranchID = P.fkMasterLanguageBranchID
                WHERE
                    P.fkParentID = @ParentID
                ORDER BY
                    CASE
                        WHEN @ChildOrderRule = 1 THEN COALESCE(PL.Created, PL2.Created)
                    END DESC,
                    CASE
                        WHEN @ChildOrderRule = 1 THEN PL.fkContentID
                    END DESC,
                    CASE
                        WHEN @ChildOrderRule = 2 THEN COALESCE(PL.Created, PL2.Created)
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 2 THEN PL.fkContentID
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 3 THEN COALESCE(PL.Name, PL2.Name)
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 5 THEN COALESCE(PL.Changed, PL2.Changed)
                    END DESC
                OPTION (OPTIMIZE FOR (@ParentID = 0))
            END
        END
    END
END
ELSE IF (@optiperfChildCount <= 10000)
BEGIN

    IF (@ChildOrderRule = 4)
    BEGIN
        SELECT
            pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
        FROM
            tblContent
        WHERE
            fkParentID=@ParentID
        ORDER BY
            PeerOrder ASC
    END
    ELSE
    BEGIN
        DECLARE @LanguageBranchID INT = -1
        SELECT @LanguageBranchID = pkID FROM tblLanguageBranch WHERE LOWER(LanguageID)=LOWER(@LanguageID)
        DECLARE @isLargeFolder INT
        SET @isLargeFolder = (SELECT CASE WHEN COUNT(*) > 10000 THEN 1 ELSE 0 END FROM tblContent WHERE fkParentID = @ParentID)

        IF (@LanguageBranchID = -1 OR @LanguageID = '')
            BEGIN
            --Special treatment for large folders when sorting by name, forcing index usage to avoid clustered index scans
            IF (@isLargeFolder = 1 AND @ChildOrderRule = 3)
            BEGIN
                SELECT
                    pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                FROM
                    tblContent AS P
                INNER JOIN
                    tblContentLanguage AS PL WITH (INDEX(IDX_tblContentLanguage_Name))                
                    ON PL.fkContentID = P.pkID
                WHERE
                    P.fkParentID = @ParentID AND P.fkMasterLanguageBranchID = PL.fkLanguageBranchID
                ORDER BY Name
            END
            ELSE 
                BEGIN
                    SELECT
                        pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                    FROM
                        tblContent AS P
                    INNER JOIN
                        tblContentLanguage AS PL ON PL.fkContentID = P.pkID
                    WHERE
                        P.fkParentID = @ParentID AND P.fkMasterLanguageBranchID = PL.fkLanguageBranchID
                    ORDER BY
                        CASE
                            WHEN @ChildOrderRule = 1 THEN PL.Created
                        END DESC,
                        CASE
                            WHEN @ChildOrderRule = 1 THEN pkID
                        END DESC,
                        CASE
                            WHEN @ChildOrderRule = 2 THEN PL.Created
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 2 THEN pkID
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 3 THEN PL.Name
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 5 THEN Changed
                        END DESC,

                        CASE
                            WHEN @ChildOrderRule = 7 THEN StartPublish
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 8 THEN StartPublish
                        END DESC
                END
            END
        ELSE
        BEGIN
            IF (@ChildOrderRule = 7 OR @ChildOrderRule = 8)
            BEGIN
                SELECT pkID AS ContentLinkID, ContentType, fkContentTypeID AS ContentTypeID, IsLeafNode
                FROM tblContent AS P
                         LEFT JOIN
                     tblContentLanguage AS PL ON PL.fkContentID = P.pkID AND PL.fkLanguageBranchID = @LanguageBranchID
                         LEFT JOIN
                     tblContentLanguage AS PL2 ON PL2.fkContentID = P.pkID AND PL2.fkLanguageBranchID = P.fkMasterLanguageBranchID
                WHERE P.fkParentID = @ParentID
                ORDER BY
                    CASE WHEN @ChildOrderRule = 7 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END,
                    CASE WHEN @ChildOrderRule = 8 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END DESC
            END
            ELSE
            BEGIN
                SELECT
                    pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                FROM
                    tblContent AS P
                LEFT JOIN
                    tblContentLanguage AS PL ON PL.fkContentID = P.pkID AND PL.fkLanguageBranchID = @LanguageBranchID
                LEFT JOIN
    	            tblContentLanguage AS PL2 ON PL2.fkContentID = P.pkID AND PL2.fkLanguageBranchID = P.fkMasterLanguageBranchID
                WHERE
                    P.fkParentID = @ParentID
                ORDER BY
                    CASE
                        WHEN @ChildOrderRule = 1 THEN COALESCE(PL.Created, PL2.Created)
                    END DESC,
                    CASE
                        WHEN @ChildOrderRule = 1 THEN PL.fkContentID
                    END DESC,
                    CASE
                        WHEN @ChildOrderRule = 2 THEN COALESCE(PL.Created, PL2.Created)
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 2 THEN PL.fkContentID
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 3 THEN COALESCE(PL.Name, PL2.Name)
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 5 THEN COALESCE(PL.Changed, PL2.Changed)
                    END DESC
            END
        END
    END
END
ELSE
BEGIN
    SELECT pkID AS ChildID INTO #children FROM tblContent WHERE fkParentID = @ParentID

    IF (@ChildOrderRule = 4)
    BEGIN
        SELECT
            pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
        FROM
            #children AS C
        INNER JOIN
            tblContent ON tblContent.pkID = C.ChildID
        ORDER BY
            PeerOrder ASC
    END
    ELSE
    BEGIN
        DECLARE @optiperfLanguageBranchID INT = -1
        SELECT @optiperfLanguageBranchID = pkID FROM tblLanguageBranch WHERE LOWER(LanguageID)=LOWER(@LanguageID)
        DECLARE @optiperfIsLargeFolder INT
        SET @optiperfIsLargeFolder = (SELECT CASE WHEN COUNT(*) > 10000 THEN 1 ELSE 0 END FROM #children)

        IF (@optiperfLanguageBranchID = -1 OR @LanguageID = '')
            BEGIN
            --Special treatment for large folders when sorting by name, forcing index usage to avoid clustered index scans
            IF (@optiperfIsLargeFolder = 1 AND @ChildOrderRule = 3)
            BEGIN
                SELECT
                    pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                FROM
                    #children AS C
                INNER JOIN
                    tblContent AS P ON P.pkID = C.ChildID
                INNER JOIN
                    tblContentLanguage AS PL WITH (INDEX(IDX_tblContentLanguage_Name))                
                    ON PL.fkContentID = P.pkID
                WHERE
                    P.fkMasterLanguageBranchID = PL.fkLanguageBranchID
                ORDER BY Name
            END
            ELSE 
                BEGIN
                    SELECT
                        pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                    FROM
                        #children AS C
                    INNER JOIN
                        tblContent AS P ON P.pkID = C.ChildID
                    INNER JOIN
                        tblContentLanguage AS PL ON PL.fkContentID = P.pkID
                    WHERE
                        P.fkMasterLanguageBranchID = PL.fkLanguageBranchID
                    ORDER BY
                        CASE
                            WHEN @ChildOrderRule = 1 THEN PL.Created
                        END DESC,
                        CASE
                            WHEN @ChildOrderRule = 1 THEN pkID
                        END DESC,
                        CASE
                            WHEN @ChildOrderRule = 2 THEN PL.Created
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 2 THEN pkID
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 3 THEN PL.Name
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 5 THEN Changed
                        END DESC,

                        CASE
                            WHEN @ChildOrderRule = 7 THEN StartPublish
                        END ASC,
                        CASE
                            WHEN @ChildOrderRule = 8 THEN StartPublish
                        END DESC
                END
            END
        ELSE
        BEGIN
            IF (@ChildOrderRule = 7 OR @ChildOrderRule = 8)
            BEGIN
                SELECT pkID AS ContentLinkID, ContentType, fkContentTypeID AS ContentTypeID, IsLeafNode
                FROM #children AS C
                         INNER JOIN
                     tblContent AS P ON P.pkID = C.ChildID
                         LEFT JOIN
                     tblContentLanguage AS PL ON PL.fkContentID = P.pkID AND PL.fkLanguageBranchID = @optiperfLanguageBranchID
                         LEFT JOIN
                     tblContentLanguage AS PL2 ON PL2.fkContentID = P.pkID AND PL2.fkLanguageBranchID = P.fkMasterLanguageBranchID
                ORDER BY
                    CASE WHEN @ChildOrderRule = 7 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END,
                    CASE WHEN @ChildOrderRule = 8 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END DESC
            END
            ELSE
            BEGIN
                SELECT
                    pkID AS ContentLinkID, ContentType, fkContentTypeID as ContentTypeID, IsLeafNode
                FROM
                    #children AS C
                INNER JOIN
                    tblContent AS P ON P.pkID = C.ChildID
                LEFT JOIN
                    tblContentLanguage AS PL ON PL.fkContentID = P.pkID AND PL.fkLanguageBranchID = @optiperfLanguageBranchID
                LEFT JOIN
    	            tblContentLanguage AS PL2 ON PL2.fkContentID = P.pkID AND PL2.fkLanguageBranchID = P.fkMasterLanguageBranchID
                ORDER BY
                    CASE
                        WHEN @ChildOrderRule = 1 THEN COALESCE(PL.Created, PL2.Created)
                    END DESC,
                    CASE
                        WHEN @ChildOrderRule = 1 THEN PL.fkContentID
                    END DESC,
                    CASE
                        WHEN @ChildOrderRule = 2 THEN COALESCE(PL.Created, PL2.Created)
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 2 THEN PL.fkContentID
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 3 THEN COALESCE(PL.Name, PL2.Name)
                    END ASC,
                    CASE
                        WHEN @ChildOrderRule = 5 THEN COALESCE(PL.Changed, PL2.Changed)
                    END DESC
            END
        END
    END
END
