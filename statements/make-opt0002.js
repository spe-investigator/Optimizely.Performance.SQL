// Derives OPT-0002 from the shipped netContentChildrenReferences.sql.
//
// Shape of the result:
//   <shipped header + order-rule lookup, verbatim>
//   child count <= 250    -> the shipped remainder, each result statement hinted
//                            OPTION (OPTIMIZE FOR (@ParentID = 0))
//   child count <= 10000  -> the shipped remainder, verbatim
//   otherwise             -> the shipped remainder, each parent filter extended with a no-op
//                            test against an empty temp table, so it compiles on first use
//
// Why tiers: SQL Server compiles every statement of an ad-hoc batch on the batch's first
// execution, for the @ParentID of that call. Whichever folder is listed first after a restart
// therefore sets the plans for every folder. Measured on the bench: a 20,000-child folder
// read 120,215 pages on a small folder's plan instead of 1,561; a 12-child folder read 1,950
// pages on a large folder's plan instead of 80. Each tier has its own copy of the statements,
// so a folder only ever shares plans with folders of its own size class.
//
// Small tier: compiled for a childless parent, i.e. seek plans. Up to about 250 children the
// seek plan reads the fewest pages; from 500 up the shipped scan plans read fewer.
// Middle tier: verbatim. It is compiled with the whole batch, for whichever folder came first,
// but every folder that runs it has 251-10,000 children.
// Large tier: 10,000 is the shipped batch's own "large folder" boundary. A statement that
// references a temp table created in the batch is not compiled with the batch but when it is
// first reached, so this tier is compiled for the first large folder actually listed. The temp
// table is empty and never written, so it adds no recompiles, and NOT EXISTS over it is always
// true, so no result changes.
//
// Every edit must match an exact, expected number of times or the script fails: a CMS upgrade
// that moves the text must break this loudly, not produce a partial rewrite.
const fs = require('fs');
const [src, dst] = process.argv.slice(2);
const original = fs.readFileSync(src, 'utf8').replace(/\r\n/g, '\n');
const SMALL = Number(process.env.OPTIPERF_SMALL_MAX ?? 250);
const log = [];

const orderLine = 'SELECT @ChildOrderRule = ChildOrderRule FROM tblContent WHERE pkID=@ParentID\n';
if (original.split(orderLine).length !== 2) throw new Error('order-rule lookup not found exactly once');
const cut = original.indexOf(orderLine) + orderLine.length;
const head = original.slice(0, cut);
const rest = original.slice(cut);

function replaceExactly(text, from, to, count, what) {
  const parts = text.split(from);
  if (parts.length - 1 !== count) throw new Error(`${what}: expected ${count} of:\n${from}\nfound ${parts.length - 1}`);
  log.push(`${what}: ${count}x ${from.split('\n').map(l => l.trim()).filter(Boolean).pop()}`);
  return parts.join(typeof to === 'function' ? to(from) : to);
}
// All three copies live in one batch, so each copy's local variables need their own names.
function renameLocals(text, prefix) {
  text = replaceExactly(text, '@LanguageBranchID', `@optiperf${prefix}LanguageBranchID`, 5, prefix);
  return replaceExactly(text, '@isLargeFolder', `@optiperf${prefix}IsLargeFolder`, 3, prefix);
}

// Small tier.
const hint = 'OPTION (OPTIMIZE FOR (@ParentID = 0))';
let small = rest;
for (const [anchor, pad] of [
  ['        PeerOrder ASC\n', '    '],
  ['                    CASE\n                        WHEN @ChildOrderRule = 8 THEN StartPublish\n                    END DESC\n', '                '],
  ['                CASE WHEN @ChildOrderRule = 8 THEN COALESCE(PL.StartPublish, PL2.StartPublish) END DESC\n', '            '],
  ['                CASE\n                    WHEN @ChildOrderRule = 5 THEN COALESCE(PL.Changed, PL2.Changed)\n                END DESC\n', '            '],
]) {
  small = replaceExactly(small, anchor, anchor + pad + hint + '\n', 1, 'small hint');
}
small = renameLocals(small, 'Small');

// Large tier.
let large = rest;
const filters = large.match(/fkParentID\s*=\s*@ParentID/g) || [];
if (filters.length !== 6) throw new Error(`large tier: expected 6 parent filters, found ${filters.length}`);
large = large.replace(/fkParentID\s*=\s*@ParentID/g, m => `${m} AND NOT EXISTS (SELECT 1 FROM #optiperfDeferCompile)`);
log.push('large defer: 6x parent filter');
large = renameLocals(large, 'Large');

const indent = t => t.replace(/\n+$/, '').split('\n').map(l => (l.length ? '    ' + l : l)).join('\n');
const out = head +
  '\n-- optiperf OPT-0002: three copies of the shipped statements, chosen by child count, so a folder\n' +
  '-- only shares plans with folders of its own size class. See make-opt0002.js for the reasoning.\n' +
  `--   <= ${SMALL}     each statement hinted OPTIMIZE FOR (@ParentID = 0) (seek plans)\n` +
  '--   <= 10000   verbatim\n' +
  '--   >  10000   compiled when first reached, for the first large folder listed\n' +
  'DECLARE @optiperfChildCount INT = (SELECT COUNT(*) FROM tblContent WHERE fkParentID = @ParentID)\n' +
  `IF (@optiperfChildCount <= ${SMALL})\n` +
  'BEGIN\n' + indent(small) + '\nEND\n' +
  'ELSE IF (@optiperfChildCount <= 10000)\n' +
  'BEGIN\n' + indent(rest) + '\nEND\n' +
  'ELSE\n' +
  'BEGIN\n' +
  '    CREATE TABLE #optiperfDeferCompile (x int)\n' +
  indent(large) + '\nEND\n';

fs.writeFileSync(dst, out.replace(/\n/g, '\r\n'));
console.log(log.join('\n'));
