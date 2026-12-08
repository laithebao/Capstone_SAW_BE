# Frontend configuration integrity finding — 2026-12-08

While running the frontend lint check, an obfuscated executable JavaScript suffix was found after the legitimate configuration in `Capstone_SAW_FE/eslint.config.js`. It uses dynamically reconstructed function names and invokes a generated function. This is unrelated to ESLint rule configuration and must not be accepted as a build instruction.

- It was present in FE HEAD `e1b6652`, before Procurement and weight purchasing changes. `git log -S 'global.o=' -- eslint.config.js` identifies commit `78788a3` as the introduction. This records repository history, not an attribution of intent to a person.
- Original file SHA-256: `4C79ED4774A211CD2CD3E1D67548888930E0ABD3861731DAA56318E00C1CAC71`.
- The lint process launched by this task was stopped. No remaining direct child of that process was found during the check.
- The suffix and its now-unused `createRequire` setup were removed. Legitimate ESLint rules, warning limits and plugin versions were preserved. No rule was disabled to obtain a pass.
- An inert copy for investigation is outside the repositories: `D:/SAWAuditArtifacts/eslint-config-preexisting-obfuscated.quarantine.txt`. It must not be renamed/imported/executed as JavaScript.
- A text scan found no occurrence of the same suffix markers in other nonignored tracked/source files. This is **not** a complete host, dependency or credential compromise assessment.

The suffix had already been invoked by the initial lint attempt before it was identified. Its complete behavior and any external transfer have not been established. Review the affected repository/CI history and credentials reachable by that process before treating the environment as trusted; rotate affected secrets as appropriate. No production credential rotation or deployment was performed by this task.

Lint is rerun with the cleaned configuration. The historical source is separately linted using an explicit **clean** configuration; the historical obfuscated configuration is never executed for baseline comparison. Existing lint findings must be distinguished from Procurement and weight purchasing regressions in the verification record.
