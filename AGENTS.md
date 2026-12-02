# Agent instructions for this repo

## Distrust pre-fork code and comments

This repo is a fork. Code and comments from before the fork are low trust.

- They are often wrong about how RimWorld works and about what the code actually does.
- Many use bad patterns or bad implementations.
- Some describe behaviour the code no longer has.

When you use them:
- **Comments aren't evidence.** Don't cite a comment, especially a pre-fork one, as proof of intended or actual behaviour. Check the claim against the code, the decompiled vanilla source and an in-game test.
- **Treat old code as unverified.** When a change touches it, test it first. If it doesn't do what we need, rewrite it or remove it instead of building on it.
- **Flag suspect code; don't delete it.** When you find old code that looks dead, broken or superseded, list it for the owner: file, what it does, why it's suspect, and a suggested fate. The owner decides on removal, so don't delete it on your own.
- **Fix comments in code you touch.** When a comment there is wrong, fix it or delete it. Write new comments plainly and briefly, and only for things the code doesn't already say.
