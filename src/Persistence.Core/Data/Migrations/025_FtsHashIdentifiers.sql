-- '#' is a word character in the full-text index, so "#30" (a PR, issue or fragment number) is one token and a
-- search for it finds that number, not every "30". With the default unicode61 tokenizer "#30" indexed as "30": on
-- Arden's store the query '#30' then hit 18 fragments, and as an identifier 3, the wanted one among them (room msg
-- 1580893132210573373). '#general' is one token too; the query builders keep '#' the same way, so the two agree.
-- Rebuilt from ContextFragments; the triggers are unchanged apart from being recreated with the table.

DROP TRIGGER IF EXISTS ContextFragments_fts_ai;
DROP TRIGGER IF EXISTS ContextFragments_fts_ad;
DROP TRIGGER IF EXISTS ContextFragments_fts_au;
DROP TABLE IF EXISTS ContextFragments_fts;

CREATE VIRTUAL TABLE ContextFragments_fts USING fts5(
    Content,
    Summary,
    content="ContextFragments",
    content_rowid="Id",
    tokenize="unicode61 tokenchars '#'"
);

CREATE TRIGGER ContextFragments_fts_ai AFTER INSERT ON ContextFragments BEGIN
    INSERT INTO ContextFragments_fts(rowid, Content, Summary)
    VALUES (new.Id, new.Content, new.Summary);
END;

CREATE TRIGGER ContextFragments_fts_ad AFTER DELETE ON ContextFragments BEGIN
    INSERT INTO ContextFragments_fts(ContextFragments_fts, rowid, Content, Summary)
    VALUES ('delete', old.Id, old.Content, old.Summary);
END;

CREATE TRIGGER ContextFragments_fts_au AFTER UPDATE ON ContextFragments BEGIN
    INSERT INTO ContextFragments_fts(ContextFragments_fts, rowid, Content, Summary)
    VALUES ('delete', old.Id, old.Content, old.Summary);
    INSERT INTO ContextFragments_fts(rowid, Content, Summary)
    VALUES (new.Id, new.Content, new.Summary);
END;

INSERT INTO ContextFragments_fts(ContextFragments_fts) VALUES ('rebuild');
