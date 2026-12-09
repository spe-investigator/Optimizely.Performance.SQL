// Derives OPT-0002 from the shipped netContentChildrenReferences.sql.
//
// Shape of the result:
//   <shipped header + order-rule lookup, verbatim>
//   IF (child count <= 10000)  -> the shipped remainder, verbatim
//   ELSE                       -> the remainder rewritten against #children
//
// 10000 is the boundary the shipped SQL itself uses for a "large folder". Below it the shipped
// plans are kept untouched; above it every statement joins a temp table of the parent's children,
// so it is compiled for the real child count instead of whichever parent was sniffed first.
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

const indent = t => t.split('\n').map(l => (l.length ? '    ' + l : l)).join('\n');
const out = head +
  '\n-- optiperf OPT-0002: folders above the shipped "large folder" boundary (10000 children) read a\n' +
  "-- temp table of the parent's children, so their plans are compiled for the real child count\n" +
  '-- rather than for whichever parent was listed first. Smaller folders run the shipped SQL verbatim.\n' +
  'IF ((SELECT COUNT(*) FROM tblContent WHERE fkParentID = @ParentID) <= 10000)\n' +
  'BEGIN\n' + indent(rest.replace(/\n+$/, '')) + '\nEND\n' +
  'ELSE\n' +
  'BEGIN\n' +
  '    SELECT pkID AS ChildID INTO #children FROM tblContent WHERE fkParentID = @ParentID\n' +
  indent(s.replace(/\n+$/, '')) + '\nEND\n';

fs.writeFileSync(dst, out.replace(/\n/g, '\r\n'));
console.log(log.join('\n'));
