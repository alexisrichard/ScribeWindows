---
type: spec
updated: {{SETUP_DATE}}
tags: [scribe, spec]
---

# Meeting treatment spec

This file tells an AI assistant how to turn the raw transcripts in `_scribe/transcripts/` into
the visible notes of this vault. The owner asks, the assistant follows this file. Edit this file
to change how future treatments behave, and add a line to the change log at the end.

## Owner

- **Name in the notes:** {{OWNER_NAME}}
- **Job:** {{ROLE}}
- **Meets:** {{COUNTERPARTS}}
- **What to keep from a meeting:** {{FOCUS}}
- **Language of the notes:** {{NOTE_LANGUAGE}}
- **Accounts:** {{ACCOUNTS}}. When it is `off`, ignore every rule about `Accounts/`.

## The raw transcript

Scribe writes one file per meeting into `_scribe/transcripts/<year>/`. Its name is
`<date>-<time>-untitled.md`, or `<date>-<title>.md` when a calendar gives a title. When the name
exists, Scribe adds `-2`, `-3`, and so on.

- Its frontmatter gives `date`, `time`, `duration_min`, `language`, `source`, `job_id`, `audio`
  and `audio_expires`. It also has `type: meeting` and the tag `meeting`: these mark a RAW
  transcript, not a treated note.
- `language_uncertain: true` means that nobody chose the language. If the text looks
  translated, tell the owner: the transcript is wrong, and a correction of the note cannot fix
  it.
- Each line is `[hh:mm:ss] **Label:** text`, or `[hh:mm:ss] text` when no label is known.
  - **Teams meetings** have two labels. `Me` is the owner's microphone. `Them` is all the
    remote people together, on one label.
  - **In-person meetings** have `S1`, `S2`, and so on. Each label is a group of similar voices,
    found by a machine. It is a clue, not a fact: two people can share a label, and one person
    can have two labels. When the speaker detection is off or fails, the lines have no label.

## Principles

1. **Never modify the raw transcript.** It is the faithful record. A correction goes into the
   treated note only.
2. **Organize by topic, not by time.** The meeting note is the record of the meeting. A fact
   that concerns a person, a project or a register goes to that note too, with a link to the
   meeting note. For a register, write the fact in full in the register, and give only a short
   form with a link in the other notes.
3. **Keep attribution light.** The substance matters more than the speaker. Name a speaker when
   it is clear, or when it changes the meaning: a decision, an order, a commitment. Set
   `attribution_confidence` in the meeting note. Never present a guess as a fact.
4. **Correct transcription errors in the treated note** with the fixes table in
   [[Glossary]]. Add each new error that you find to that table.
5. **Never invent.** If a passage is not clear, write "(unclear, hh:mm:ss)". If you are not sure
   of the spelling of a name, write "(sp?)" after it.
6. **Links for entities, tags for themes.** Each person, project and register gets a
   `[[link]]`. A tag is a theme from the list in **Tags**.

## Backlog

A raw transcript is in the backlog when no meeting note has its `job_id`. A meeting note gives
the `job_id` of each transcript that it uses: one meeting can have two recordings. "Treat my new
transcripts" means: treat each backlog transcript, the oldest first.

A transcript with no substance (a test, a short false start) still gets a meeting note, with
`skipped: true` and the reason in one line. This keeps the backlog correct.

## Steps

1. Read the raw transcript, [[Glossary]], each note in `Context/`, and the lists of `People/`,
   `Projects/` and `Accounts/`. Open the notes that the meeting concerns.
2. Identify the participants with the `People/` notes and the content. Create a People note for
   each new person who matters (template below). Add new facts to existing People notes. Do not
   rewrite them.
3. Write the meeting note in `Meetings/<year>/`, named
   `YYYY-MM-DD <person or topic> - <short description>.md` (template below).
4. Add the new facts to the `Projects/` notes that the meeting concerns, under a dated heading,
   with a link to the meeting note. Do the same for the `Accounts/` note of each client that the
   meeting gives a fact about.
5. Examine the table in **Registers**, row by row. Update each register that the meeting
   feeds.
6. Write the list of updated registers in the `context_updated:` field of the meeting note, or
   `[]`. This makes a missed update visible.
7. Report to the owner in a short summary:
   - the notes that you created or changed;
   - the unclear passages;
   - each proposal: a new register, a new tag, or a change to this file.

   Do not create a register or a tag without the owner's agreement.

## Registers

A register is a note in `Context/` that many meetings feed: a table or a list, not a story.
**This table is the index: a register exists only if it has a row here.**

| Register | What it holds | Update it when the meeting gives |
|---|---|---|
| [[Glossary]] | Terms, acronyms, names, and the transcription fixes | A new term, or a new transcription error |
| [[Open questions]] | The unknowns that block a decision | A new blocking question, or an answer to one |
| [[To-do]] | The owner's actions, with the due date and the source | An action for the owner. Move the done items to Done |
{{CONTEXT_ROWS}}

**Project or register?** A fact about one workstream goes to its Project note. A fact that
belongs in a list (a person's role, a figure, a decision, a system) goes to the register, even
if a Project note also gives it.

**Keep a register current.** Give the date and the source meeting of each new fact. Change
the `updated:` field in its frontmatter.

**Create** a register when one topic appears in three or more meetings, no Project note owns it,
and its facts form a list. **Retire** a register that nobody uses: move it to
`Context/Archive/`, and write at its top why and where its content went. Create or retire a
register only with the owner's agreement, and change this table at the same time.

## Accounts

`Accounts/` holds one note per client, named `<Client> account.md`. It holds the client as a
whole: the organization, the contacts, what the owner sells or does there, the open threads,
and a dated log.

- One note per group, not per entity. The entities of a group are sections of one note.
- A workstream at a client with its own story (a bid, an engagement) is a Project note. The
  Account note links to it.
- Each client contact has a People note that links to the Account note.
- Create an Account note when a client is in two or more meetings, or has an open thread.

## Tags

Use only the tags below. To add a tag, add it here first, with its meaning. Do not create a
synonym of a tag that exists.

**Structural, one per note, the same as its folder:** `meeting-note`, `person`, `project`,
`context`, `account`. (The raw transcripts use `meeting`. Do not use it on a treated note.)

**Themes, one to five per note:**

| Tag | Covers |
|---|---|
{{THEME_TAGS}}

## Meeting note template

```markdown
---
type: meeting-note
date: YYYY-MM-DD
duration_min: NN
language: fr | en
attendees:
  - "[[Person]]"
  - {{OWNER_NAME}}
attribution_confidence: high | medium | low
projects:
  - "[[Project]]"
source_transcript:
  - "[[<raw transcript file name, without .md>]]"
job_id:
  - <job_id of the raw transcript>
tags: [meeting-note, ...]
context_updated: ["[[Register]]", ...]   # or []
---

# <Who or what>

## Summary
Three to six points: what really mattered.

## <One section per main topic>
The facts, with corrected terms and [[links]]. Give the timestamp (00:09:38) of each fact that
is worth a second listen: it points into the archived audio.

## Decisions
Only real decisions. "We discussed X" is not a decision.

## Actions
- [ ] Owner - action (due date, if given)

## Open questions
```

## Person note template

```markdown
---
type: person
role: <best current knowledge>
aliases: [<other spellings, and transcription errors of the name>]
tags: [person, ...]
---

# <Name>

One paragraph: role, scope, what this person cares about.

## Facts
- YYYY-MM-DD - fact (from [[meeting note]])

## Identification cues
What helps to recognize this person in a transcript: topics, words, way of speaking.
```

## Project note template

```markdown
---
type: project
status: active | watching | done
tags: [project, ...]
---

# <Project>

One paragraph: what it is.

## Log
### YYYY-MM-DD - from [[meeting note]]
- facts, changes, quotes
```

## Account note template

```markdown
---
type: account
status: active | watching | dormant
tags: [account, ...]
---

# <Client> account

One paragraph: the client (sector, size), and what the owner does there today.

## Contacts
- [[Person]] - role

## What we do there
Offers, engagements, bids won or lost, with sources.

## Open threads
- Thread - status, next step, owner. Link the Project note if there is one.

## Log
### YYYY-MM-DD - from [[meeting note]]
- facts, changes, quotes
```

## Change log

- {{SETUP_DATE}} - Created by the setup assistant from the Scribe vault kit.
