# Plugin Skill Routers

Per-plugin auto-trigger routes imported from the Gemini/Antigravity config and
deduplicated against the global `skill-auto-router.md`. The global router keeps
precedence and cross-plugin disambiguation; this file only adds the routes it
does not already define. Do not duplicate a route in both files.

## Office & Document Tooling

| Skill | Auto-Trigger Condition | Notes |
| :--- | :--- | :--- |
| `docx` | Creating, reading, editing, or formatting `.docx` / `.dotx` Word documents (reports, memos, letters, templates, tables of contents, tracked changes). | Do not use for PDFs, spreadsheets, or Google Docs. |
| `xlsx` | Creating, reading, editing, cleaning, or converting `.xlsx`, `.xlsm`, `.xltx`, `.csv`, or `.tsv` when a spreadsheet is the primary input or output. | Do not use when the deliverable is a Word doc, HTML report, or standalone script. |
| `pptx` | Creating, reading, parsing, editing, or splitting `.pptx` / `.potx` slide decks, pitch decks, or presentations. | — |
| `pdf` | Reading/extracting text or tables, creating, merging/splitting, rotating, watermarking, filling forms, encrypting, or OCR on PDFs. | — |

## Superpowers Process Skills

Follow `using-superpowers` discipline on every software workflow task: check and
load the matching process skill **before** responding, exploring, or writing code.
`brainstorming`, `spec-driven-development`, and `writing-plans` are already routed
by the global `skill-auto-router.md` and are intentionally not repeated here.

| Category | Skill | Auto-Trigger Condition |
| :--- | :--- | :--- |
| **Meta & Discipline** | `using-superpowers` | Starting any conversation/task to determine required process skills before acting (skip if running as a delegated subagent). |
| **Meta & Discipline** | `diagnosing-superpowers` | User asks why a superpowers session went wrong, stalled, ignored plans, was slow/expensive, or wants a superpowers bug report. |
| **Ideation & Planning** | `using-git-worktrees` | Starting feature work needing workspace isolation or before executing an implementation plan. |
| **Execution** | `executing-plans` | Executing an approved implementation plan inline in the current session. |
| **Execution** | `subagent-driven-development` | Executing an implementation plan with independent tasks suited to subagent delegation in the current session. |
| **Execution** | `dispatching-parallel-agents` | Facing 2+ independent tasks with no shared state or sequential dependencies. |
| **Quality & Debugging** | `test-driven-development` | Implementing any feature or bugfix — write failing tests before implementation code. |
| **Quality & Debugging** | `systematic-debugging` | Encountering any bug, test failure, or unexpected behavior; pair with `systemic-bug-fixing` (holistic sibling and domino audit) before proposing fixes. |
| **Quality & Debugging** | `verification-before-completion` | Before claiming work is complete, fixed, or passing, or before committing/creating PRs (run fresh verification commands first). |
| **Review & Delivery** | `requesting-code-review` | Completing tasks, major features, or before merging to verify work against requirements. |
| **Review & Delivery** | `receiving-code-review` | Receiving code review feedback — verify suggestions technically before applying them. |
| **Review & Delivery** | `finishing-a-development-branch` | Implementation is complete and all tests pass, to decide how to integrate/merge/PR the branch. |
| **Authoring** | `writing-skills` | Creating new skills, editing existing skills, or verifying skills before deployment. |

## Engineering Discipline

| Skill | Auto-Trigger Condition | Precedence / Notes |
| :--- | :--- | :--- |
| `codebase-design` | Designing or improving module boundaries, deepening shallow modules, placing seams, or improving testability and AI-navigability. | — |
| `api-and-interface-design` | Designing REST/GraphQL endpoints, public APIs, module boundaries, or frontend-backend type contracts. | — |
| `context-engineering` | Starting a new project context setup, configuring rules/context files, or diagnosing degraded agent context quality. | — |
| `security-and-hardening` | Handling untrusted input, auth/sessions/cookies, OWASP checks, third-party integrations, dependency audits, or GDPR/CCPA privacy compliance. | — |
| `humanizer` | Writing or editing user-facing prose/docs to remove AI writing clichés (not-X-but-Y contrasts, forced triads, stock AI words, filler). | — |
| `find-skills` | User asks how to do X or looks for an installable skill/capability not yet available. | — |

## Web Stack

| Domain | Skill | Auto-Trigger Condition |
| :--- | :--- | :--- |
| **React Architecture** | `vercel-composition-patterns` | Refactoring components with boolean prop proliferation, building component libraries, compound components, render props, context providers, or React 19 component APIs. |
| **React Native / Expo** | `vercel-react-native-skills` | Building or optimizing React Native / Expo mobile components, lists, animations, styling, or native modules. |
| **Supabase Platform** | `supabase` | Any Supabase task: Auth/SSR (`supabase-js`, `@supabase/ssr`), RLS debugging, Edge Functions, Storage, Realtime, Vectors, Cron/Queues, CLI/MCP, schema/migrations, or Logs Explorer. |

## Manual-Only Guardrails

Manual-only skills (`caveman`, `caveman-compress`, `caveman-review`, `ponytail`,
`hallmark`, `grill-me`, `handoff`, `improve-codebase-architecture`, `to-spec`,
`to-tickets`, `wait-what`) stay defined by the global `skill-auto-router.md`.
Never auto-trigger them from this file.
