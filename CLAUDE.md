# CLAUDE.md

The project instructions live in the Copilot instructions file; read and follow them:

@.github/copilot-instructions.md

## Builds
Builds, tests and image builds run on the build box, not locally.
Put `bb` in front of the command: `bb dotnet test`, `bb npm run build`.
`bb` copies the working directory there first, so uncommitted changes come along.

### When the build box does not answer
`bb` asks the box first. If it does not answer, or the copy to it fails, nothing has run there,
so `bb` runs the command here on this Mac instead and says so in a banner. This Mac has the SDK
that `global.json` pins; it has no `kind`, so live tests do nothing here.
- Say in your report when a result came from this Mac and not from the build box.
- A connection lost after the command started on the box is not run again here, because the
  command may have done part of its work. Rerun it yourself.
- A script that syncs with `bb true` and then starts a job on the box over ssh must sync with
  `BB_NO_FALLBACK=1 bb true`. Otherwise a dead box "syncs" here, and the job later runs on the
  box's stale copy.
- `BB_LOCAL=1 bb ...` runs here on purpose.

### Clean up after every build
Whatever a piece of work built or left behind is removed when the work is done: its PR merged or
closed, or the work given up. Clean up only what you made.

On the build box:
- `bb --clean`, run in the checkout, removes that checkout's copy (`/srv/build/<folder>`) and
  everything built from it.
- Remove your scripts, logs and saved copies (`.orig`) from `/srv/build/logs`.
- Delete the kind namespaces and clusters your live tests made, and the Docker images you built.
- Look at `df -h /` before a long run. The disk filled up on 2026-12-21 and every build stopped.
- Never remove another checkout's folder, or a cache or volume you did not make; ask first.

On this Mac:
- After a build ran here, `bb --clean-local` removes the `bin/` and `obj/` folders it made.
- Remove the worktree (`git worktree remove`) and its local branch once the PR is merged or
  closed, and your files in the session scratchpad.
