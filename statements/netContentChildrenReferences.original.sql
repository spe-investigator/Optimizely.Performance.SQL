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
