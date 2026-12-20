# Agent instructions for this repo

## Trunk-based development

`main` is the only integration branch. Keep it functional and ready to release.

- Fetch `origin` before starting work. Use a dedicated worktree and a short-lived branch based on the latest `origin/main` for each task. Never create or use `dev` as an integration branch.
- Open focused pull requests against `main`. Split large features into independently testable, mergeable changes. Keep unfinished functionality disabled where practical.
- Before merging, bring the branch up to date with `origin/main`, run the relevant tests and verify that CI passes.
- Merge only with explicit owner approval. Push directly to `main` only when the owner explicitly requests it.
- After merging, remove the task's branch and worktree once you've verified that all intended work landed and no uncommitted work remains. Leave other agents' worktrees alone.
- Only bump `modVersion`, tag a release or publish from `main` when the owner explicitly requests that action.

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

## Vanilla is the spec

This mod makes vanilla work across multiple floors. It has behaviour of its own, but only where vanilla has none. Where vanilla already defines a behaviour, use vanilla's. A player should see what vanilla would do if vanilla had floors.

Before you write or change a behaviour, read the decompiled vanilla code to see whether vanilla already covers it. If it does, do the same thing across floors. For every check, exclusion, list, fallback or special case that changes what the game does, ask: can I point to the vanilla code that does this? If you can't, don't add it. This applies even when the addition seems safer. If vanilla excludes something, exclude it. If vanilla allows it, allow it. If vanilla errors, error.

This rule covers behaviour, not the mod's own plumbing. Code that makes floors work has no vanilla counterpart and may need its own checks. Those checks must not change the outcome vanilla would give.

Past agents broke this by being cautious. Each extra guard made the mod behave differently from what players expect, and those differences are bugs.

A departure from vanilla is the owner's decision. If vanilla's behaviour can't work across floors, or a case needs behaviour that vanilla doesn't have, stop and ask what it should be.

## Random number usage

New implementations may consume extra random numbers. They do not need to match the number or order of vanilla's random draws. A different result for the same seed compared with vanilla is acceptable. Don't add bookkeeping or isolate random draws solely to preserve vanilla's sequence, or flag that difference alone in review.

If you use `Rand.PushState` for another reason, still pair it with `Rand.PopState` in a `finally` block.
