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

Tasks cannot currently be created or linked from a chat with worktrees. Use a separate chat without worktrees for a task. Existing tasks keep their existing workspace bindings.

LLMAssistant does not automatically remove worktrees or their branches. A failed operation, deleted chat, or interrupted server may leave a worktree behind. To locate worktrees associated with an authorized checkout, inspect `git worktree list` from that repository. Check each worktree's branch, status, and uncommitted and untracked files before deciding what to keep. Preserve any needed work before using Git's own cleanup commands; do not force-remove a worktree containing work you need. A reserved child session whose worktree creation failed can be archived after reviewing any partial Git state.
