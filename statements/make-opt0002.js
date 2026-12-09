// Derives OPT-0002 from the shipped netContentChildrenReferences.sql.
//
// Shape of the result:
//   <shipped header + order-rule lookup, verbatim>
//   count <= 250              -> the shipped remainder, each statement hinted OPTIMIZE FOR (@ParentID = 0)
//   count <= 10000            -> the shipped remainder, verbatim
//   else                      -> the remainder rewritten against #children
//
// 10000 is the boundary the shipped SQL itself uses for a "large folder"; above it every statement
// joins a temp table of the parent's children, so it is compiled for the real child count. Splitting
// the rest at 250 keeps small folders and mid-size folders from sharing (and stealing) each other's plans.
//
// Every substitution must match an exact, expected number of times or the script fails: a CMS
// upgrade that moves the text must break this loudly, not produce a partial rewrite.
const fs = require('fs');
const [src, dst] = process.argv.slice(2);
const original = fs.readFileSync(src, 'utf8').replace(/\r\n/g, '\n');

const orderLine = 'SELECT @ChildOrderRule = ChildOrderRule FROM tblContent WHERE pkID=@ParentID\n';
if (original.split(orderLine).length !== 2) throw new Error('order-rule lookup not found exactly once');
const cut = original.indexOf(orderLine) + orderLine.length;
const head = original.slice(0, cut);
const rest = original.slice(cut);

let s = rest;
const log = [];
function swap(from, to, count) {
  const parts = s.split(from);
  if (parts.length - 1 !== count) throw new Error(`expected ${count} of:\n${from}\nfound ${parts.length - 1}`);
  s = parts.join(to); log.push(`${count}x  ${from.split('\n').map(l => l.trim()).filter(Boolean)[0]}`);
}

// Index-order branch.
swap(`    FROM
        tblContent
    WHERE
        fkParentID=@ParentID
    ORDER BY`,
`    FROM
        #children AS C
    INNER JOIN
        tblContent ON tblContent.pkID = C.ChildID
    ORDER BY`, 1);
// The large-folder test counts the materialised set.
swap('FROM tblContent WHERE fkParentID = @ParentID)', 'FROM #children)', 1);
// Master-language branches (the alphabetical large-folder branch keeps Optimizely's own index hint).
swap(`                tblContent AS P
            INNER JOIN
                tblContentLanguage AS PL WITH (INDEX(IDX_tblContentLanguage_Name))`,
`                #children AS C
            INNER JOIN
                tblContent AS P ON P.pkID = C.ChildID
            INNER JOIN
                tblContentLanguage AS PL WITH (INDEX(IDX_tblContentLanguage_Name))`, 1);
swap(`                    tblContent AS P
                INNER JOIN
                    tblContentLanguage AS PL ON PL.fkContentID = P.pkID`,
`                    #children AS C
                INNER JOIN
                    tblContent AS P ON P.pkID = C.ChildID
                INNER JOIN
                    tblContentLanguage AS PL ON PL.fkContentID = P.pkID`, 1);
swap('P.fkParentID = @ParentID AND P.fkMasterLanguageBranchID = PL.fkLanguageBranchID',
     'P.fkMasterLanguageBranchID = PL.fkLanguageBranchID', 2);
// Requested-language branches.
swap(`            FROM tblContent AS P
                     LEFT JOIN`,
`            FROM #children AS C
                     INNER JOIN
                 tblContent AS P ON P.pkID = C.ChildID
                     LEFT JOIN`, 1);
swap(`            WHERE P.fkParentID = @ParentID
            ORDER BY`, `            ORDER BY`, 1);
swap(`            FROM
                tblContent AS P
            LEFT JOIN`,
`            FROM
                #children AS C
            INNER JOIN
                tblContent AS P ON P.pkID = C.ChildID
            LEFT JOIN`, 1);
swap(`            WHERE
                P.fkParentID = @ParentID
            ORDER BY`, `            ORDER BY`, 1);
// Both copies live in one batch, so the large path's local variables need their own names.
swap('@LanguageBranchID', '@optiperfLanguageBranchID', 5);
swap('@isLargeFolder', '@optiperfIsLargeFolder', 3);

if (/fkParentID\s*=\s*@ParentID/.test(s)) throw new Error('a parent filter was left behind in the large path');

// Small path (child count <= SMALL): the shipped statements, each hinted to compile for a childless
// parent, so a seek plan. Without the hint, whichever folder is listed first after a restart sets
// the plan for everyone: a large folder first left small-folder calls at 1,950 reads and 7 ms each
// instead of 84 reads and 0.25 ms. The seek plan wins on reads up to about 250 children; between
// 250 and 500 the shipped scan plans start to read less, so the middle tier keeps them unhinted.
const SMALL = Number(process.env.OPTIPERF_SMALL_MAX ?? 250);
const hint = 'OPTION (OPTIMIZE FOR (@ParentID = 0))';
let small = rest;
function hintAfter(anchor, pad) {
  const parts = small.split(anchor);
  if (parts.length !== 2) throw new Error(`small-path anchor not found exactly once:\n${anchor}`);
  small = parts.join(anchor + pad + hint + '\n');
  log.push(`hint after: ${anchor.split('\n').map(l => l.trim()).filter(Boolean).pop()}`);
}
hintAfter('        PeerOrder ASC\n', '    ');
hintAfter('                    CASE\n                        WHEN @ChildOrderRule = 8 THEN StartPublish\n                    END DESC\n', '                ');
hintAfter('                CASE WHEN @ChildOrderRule = 8 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END DESC\n', '            ');
hintAfter('                CASE\n                    WHEN @ChildOrderRule = 5 THEN COALESCE(PL.Changed, PL2.Changed)\n                END DESC\n', '            ');
function rename(text, from, to, count) {
  const parts = text.split(from);
  if (parts.length - 1 !== count) throw new Error(`small path: expected ${count} of ${from}, found ${parts.length - 1}`);
  return parts.join(to);
}
small = rename(small, '@LanguageBranchID', '@optiperfSmallLanguageBranchID', 5);
small = rename(small, '@isLargeFolder', '@optiperfSmallIsLargeFolder', 3);

const indent = t => t.split('\n').map(l => (l.length ? '    ' + l : l)).join('\n');
const out = head +
  '\n-- optiperf OPT-0002: three tiers by child count, so each tier\'s plans are compiled for folders\n' +
  '-- of its own size rather than for whichever folder was listed first.\n' +
  `--   <= ${SMALL}     shipped SQL, each statement hinted OPTIMIZE FOR (@ParentID = 0) (seek plans)\n` +
  '--   <= 10000   shipped SQL verbatim\n' +
  "--   >  10000   shipped SQL against a temp table of the parent's children (10000 is the\n" +
  '--              shipped "large folder" boundary)\n' +
  'DECLARE @optiperfChildCount INT = (SELECT COUNT(*) FROM tblContent WHERE fkParentID = @ParentID)\n' +
  `IF (@optiperfChildCount <= ${SMALL})\n` +
  'BEGIN\n' + indent(small.replace(/\n+$/, '')) + '\nEND\n' +
  'ELSE IF (@optiperfChildCount <= 10000)\n' +
  'BEGIN\n' + indent(rest.replace(/\n+$/, '')) + '\nEND\n' +
  'ELSE\n' +
  'BEGIN\n' +
  '    SELECT pkID AS ChildID INTO #children FROM tblContent WHERE fkParentID = @ParentID\n' +
  indent(s.replace(/\n+$/, '')) + '\nEND\n';

fs.writeFileSync(dst, out.replace(/\n/g, '\r\n'));
console.log(log.join('\n'));
