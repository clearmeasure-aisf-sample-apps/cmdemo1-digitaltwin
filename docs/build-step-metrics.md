# Build-step metrics convention (`twin-build-metrics/v1`)

Any CI job can report a build step's numbers to the digital twin by publishing a **check run** on the commit (#83, ADR-048).
The twin reads the check from the `check_run` webhook. It needs no per-repository code and no credential.

## The check run

| Field | Value |
|---|---|
| `name` | `metrics / <step>`, for example `metrics / unit-tests` (recommended; the marker below decides) |
| `head_sha` | the commit the build ran on (for a pull request, its head commit) |
| `status` | `completed` (a check that is not completed is ignored) |
| `conclusion` | `success` or `neutral` (passed), `failure`, `timed_out` or `action_required` (failed), `cancelled`, or `skipped`. This becomes the step's outcome |
| `output.summary` | the marker line, then one fenced `json` block (any other text may come before or after) |

````markdown
<!-- twin-build-metrics/v1 -->
```json
{"schema":"twin-build-metrics/v1","step":"unit-tests","kind":"tests","runId":123456789,"runAttempt":1,
 "suite":"unit","tests":{"passed":1198,"failed":2,"skipped":0}}
```
````

## The block

Common members:

| Member | Required | Meaning |
|---|---|---|
| `schema` | yes | `twin-build-metrics/v1` |
| `step` | yes | step name, at most 100 characters: letters, digits, space and `. _ ( ) / -`, starting with a letter or digit |
| `kind` | yes | `tests`, `coverage`, `warnings`, `architecture` or `findings` |
| `runId`, `runAttempt` | recommended | the GitHub Actions run (`github.run_id`, `github.run_attempt`). They link the step to its build. Without them the step has no build |

Members by kind (numbers are whole and non-negative unless noted):

| `kind` | Members | Step kind in the twin |
|---|---|---|
| `tests` | `suite`: `unit`, `integration` or `acceptance`; `tests: {passed, failed, skipped?}` | unitTests, integrationTests, acceptanceTests |
| `coverage` | `coverage: {linePercent, baselinePercent?}`, each a percentage from 0 to 100; `null` or no baseline means report only | coverageRatchet |
| `warnings` | `warnings: {count, warningsAsErrors?}` (distinct compiler and analyzer diagnostics) | compile |
| `architecture` | `architecture: {violations, rules?}`: failed and total architecture rule checks (the reference publisher counts the test cases in the architecture test classes) | architectureRules |
| `findings` | `findings: {category: security or static-analysis, tool?, critical, high, medium, low}`, counting new findings only | securityScan or staticAnalysis |

The whole block is at most 16 KB. A block that breaks any rule is not a report: the check stays an ordinary, ignored check run.

## In the twin

- Fact: `twin.build.metrics.reported` (subject `<repo>:metrics:<runId>:<runAttempt>:<step>`).
- Domain event: `BuildStepCompleted` with `metrics`, using the same `buildId` as the run's jobs. Its title gives the numbers, for example `Work Orders UI build step 'unit-tests' failed: 1,198 passed, 2 failed, 0 skipped`. A failed metrics step is one of the steps that "Build failed" names.

## Publishing

`scripts/ci/build_metrics.py` is the reference publisher (Python 3, standard library only). Its job needs `permissions: checks: write`; it uses `GITHUB_TOKEN` and nothing else.

```yaml
      - name: Build step metrics (twin-build-metrics/v1)
        if: always()
        continue-on-error: true
        env:
          GITHUB_TOKEN: ${{ github.token }}
          HEAD_SHA: ${{ github.event.pull_request.head.sha || github.sha }}
        run: |
          python3 scripts/ci/build_metrics.py tests --step unit-tests --suite unit --trx 'TestResults/**/*.trx'
          python3 scripts/ci/build_metrics.py coverage --step coverage --cobertura 'TestResults/**/coverage.cobertura.xml' --baseline coverage-baseline.json
          python3 scripts/ci/build_metrics.py warnings --step warnings --log build-metrics/compile.log --warnings-as-errors
          python3 scripts/ci/build_metrics.py architecture --step architecture --trx 'TestResults/**/*.trx' --class-contains .Architecture.
          python3 scripts/ci/build_metrics.py findings --step security-scan --category security --tool CodeQL --sarif 'codeql-results/*.sarif'
```

The publisher reports and never gates: the build's own jobs stay the gates. Missing inputs (the step did not run) or a read-only token (a fork pull request) write nothing and exit 0. The same block also goes to the job summary.

Who publishes today: `cmdemo1-digitaltwin` (warnings, tests, architecture) and `cmdemo1-workorders` (tests per suite, coverage, warnings, architecture, CodeQL and Qodana findings).
