# Code project worktrees and PR stacks

Code projects can link existing local folders, including Git checkouts. A worktree gives one chat or session a separate working directory and branch for one of those repositories. Git worktrees share their repository's history and references, but each has its own checked-out files and staging area.

## Create a worktree for a project chat

1. Open a Code chat bound to a project and select **Worktrees** in the Code panel.
2. Select a project repository and choose **Create worktree**. The project member must be the root of an existing Git repository with a committed HEAD.
3. Continue working in the chat. The selected member now resolves to the new worktree for that chat. You can create worktrees for other project repositories separately.

The new branch starts from the selected checkout's committed HEAD. Uncommitted changes and untracked files are not copied. Creating a worktree requires the user's Code Mode and LLM Tool Shell Exec permissions: Git checkout can run repository-configured hooks and filters. The operation is unavailable when SwarmUI runs with `--no_persist`.

Other project members remain shared unless they have their own worktrees. Worktrees prevent direct file collisions between separate checkouts, but changes may still conflict when branches are combined. They are not a security sandbox: shell commands run with the SwarmUI server's operating-system permissions.

## Parallel agent sessions

When starting a child session with the session tool, the model can request `isolation: worktree` for a project member. A multi-member project requires a `workspaceId`. This action requires an interactive user approval and the shell-execution permission; a background session cannot independently approve and create another isolated session. It starts from the selected parent checkout's committed HEAD; it does not copy uncommitted changes. Other project members remain shared.

Without the isolation option, child sessions inherit the parent's worktree bindings and can edit the same files. For independent parallel work on the same repository, request a separate worktree for each session and review how to integrate their changes.

## Preview a PR stack

In a project Code chat, **PR stack** checks a list of local branch names in dependency order, from the bottom branch to the top. Each branch must descend from the previous branch and contain a different commit. The selected workspace must be the repository root.

For a recognized `github.com` origin, the preview provides GitHub compare links for each layer. Push the branches using your own authorized Git workflow, then use the links to create pull requests from bottom to top. GitHub can offer to recognize an existing chain as a stack. [GitHub's stack documentation](https://docs.github.com/en/pull-requests/how-tos/create-pull-requests/creating-stacked-pull-requests) explains the workflow and current restrictions.

The preview runs locally and does not push or create PRs. Once the PRs exist, you can enter their numbers and a GitHub token to link them as a native GitHub stack. Review the repository, branches, commit IDs, and PR numbers in the confirmation before submitting. The token needs GitHub's pull-request write permission for the repository; LLMAssistant uses it for that request and does not save it. Token submission requires HTTPS or a local loopback connection.

LLMAssistant checks that the GitHub PRs are open, in the same repository, and match the reviewed branch names and commit IDs immediately before requesting the link. GitHub's stack API does not provide an atomic commit precondition, so branches could still change between that check and the link; verify the final stack on GitHub. If the request cannot confirm the result, check GitHub before retrying. LLMAssistant does not use the server's GitHub CLI credentials. GitHub stacks require their branches to be in the same repository.

## Tasks and recovery

Tasks made from a worktree-bound project chat can retain its confirmed project and worktree bindings. Scheduled runs use the **same worktree** as the source chat, not a fresh copy per run. This includes workspace-change triggers and `workspace.changed` conditions. Other members of the project follow the task's saved bindings. If a task selects a different project member, review and confirm its folders in Tasks before it runs. Existing schedules keep their previous bindings.

Scheduled runs, other chats and agents are not serialized across a shared worktree. They can make conflicting changes, particularly when shell commands or external programs write files. Use a separate worktree for independent parallel work and avoid running multiple writers against the same one. A worktree is not a security sandbox.

The **Worktrees** panel lists managed worktrees and lets you release the current chat's binding, attach an unreferenced worktree, or request removal of an unreferenced worktree. A released binding leaves its files and branch intact. If the original project has changed or was deleted, use **Detach project** in the Code panel to review a standalone workspace and release the saved project bindings. A chat that created or is linked to a task, or has child sessions, must first have those dependencies removed or unlinked before changing its binding—even when a task is disabled.

Removal never uses Git's force option and does not delete the branch. LLMAssistant refuses removal when a saved chat, session or task still references the worktree, or when Git reports a lock, changes, ignored files, submodules, or detached HEAD. It also refuses an unsafe or unavailable path, overlap with protected Swarm folders, or an empty directory that Git would not report. Close programs using the worktree first: another program can still change its files between the final check and Git's removal. If a failed or interrupted child creation leaves a pending session, archive it before managing preserved worktrees. Worktrees left by a failure can also be inspected with `git worktree list` from the authorized repository.
