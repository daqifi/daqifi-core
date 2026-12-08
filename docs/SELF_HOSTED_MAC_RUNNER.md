# Self-hosted Mac runner for the merge queue

CI's macOS test leg normally runs on GitHub's hosted macOS pool, where a runner can take
10+ minutes to arrive. It can instead run on a Mac you register as a self-hosted runner.
The switch is the repository variable `MACOS_RUNNER`:

| `MACOS_RUNNER` | `pull_request` | `merge_group` and `push` to `main` |
|---|---|---|
| unset (default) | no macOS leg | `macos-latest` (GitHub-hosted) |
| `self-hosted` | no macOS leg | the self-hosted Mac |

Pull requests never run on the self-hosted machine, so it only runs code a maintainer
already put in the merge queue, or code already on `main`.

## Security: what the machine is exposed to

A runner executes the job's code as the macOS user that runs the runner service. That code
includes every queued PR and every NuGet package's build targets (MSBuild runs package
`.targets` files during build). Assume anything that user can read or change, a job can too.

- **Use a dedicated machine, or at least a dedicated macOS user.** Never run the runner as
  your own account on a personal laptop: a job could read your SSH keys, `gh` and cloud
  credentials, browser data and documents, and could leave launch agents or shell-profile
  changes behind. A separate standard (non-admin) user is a reasonable minimum. A
  throwaway VM per job (e.g. Tart) or a dedicated Mac mini is a real boundary.
- **Require approval for fork PR workflows.** A pull request from a fork runs *its own*
  copy of `ci.yml`, so a fork could edit `runs-on` to target this runner. In
  Settings → Actions → General, set the approval setting for fork pull request
  workflows to **Require approval for all external contributors**, and don't approve a fork run
  that touches `.github/`.
- **Don't leave hardware attached that tests shouldn't touch.** The suite's hardware tests
  only run when their `DAQIFI_*` environment variables are set, which the runner does not
  set, but a malicious job could still open any device the runner user can.

The runner only makes outbound HTTPS connections to GitHub; it opens no inbound ports.

## Setup

1. **Create a user for the runner** (System Settings → Users & Groups → Add User, Standard),
   and log in as that user for the remaining steps.
2. **Register the runner** at Settings → Actions → Runners → New self-hosted runner → macOS,
   ARM64, and follow GitHub's download and `./config.sh` steps. When asked for labels, add
   `daqifi-core-queue` (the defaults `self-hosted`, `macOS` and `ARM64` are added for you).
3. **Run it as a service** so it survives logout and restarts:
   ```bash
   ./svc.sh install
   ./svc.sh start
   ```
4. **Keep the Mac awake** while it serves the queue (System Settings → Energy → prevent
   automatic sleeping), or turn the switch off whenever it is asleep or away.
5. **Turn the switch on:**
   ```bash
   gh variable set MACOS_RUNNER --body self-hosted --repo daqifi/daqifi-core
   ```

The job installs .NET with `actions/setup-dotnet`, so the Mac needs no SDK of its own.

## Turning it off

```bash
gh variable delete MACOS_RUNNER --repo daqifi/daqifi-core
```

Do this **before** the machine goes offline. A job targeting a self-hosted runner that
isn't connected waits for one instead of falling back to GitHub's pool, and the merge
queue ejects the PR once the `build` check times out.

## Throughput

One runner runs one job at a time, and the merge queue builds up to 5 groups at once, so
a single runner handles queue entries one after another (~3.5 min each). If that becomes
the bottleneck, register a second runner instance in another folder with the same label.
