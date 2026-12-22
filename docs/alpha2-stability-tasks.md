# KeyMan 알파 안정화 작업

2026-12-22 KST · 기준 1674c87

| 작업 | orchestrator | owner | model | effort | depends_on | parallel_group | files | verification | status |
|---|---|---|---|---|---|---|---|---|---|
| CLI 오류 출력 수정 및 회귀 검사 | Codex | Codex | GPT-6 | medium | 분석·설계 | A | src/KeyMan.Cli/Program.cs, tests/KeyMan.McpTests/SecretLeakContractTests.cs | 인라인 정상·순서 오류·옵션 형태·종료 코드 | 구현 및 정적 검토 완료 |
| WPF 연속 복사, 삭제 확인 및 서비스 기본값 | Codex | Codex | GPT-6 | high | 조회 계약 | B | src/KeyMan, tests/KeyMan.UiTests | 대기 중 재복사 및 동명 키 구별 | 구현 및 정적 검토 완료 |
| 가져오기 충돌 검사 | Codex | Codex | GPT-6 | medium | 설계 | B | tools/Import-Env.ps1, tests/KeyMan.SmokeTests/ImporterTests.cs | 등록 전 중단 및 기존 데이터 보존 | 구현 및 정적 검토 완료 |
| 조회 잠금, 중복 무변경, CLI·MCP 선택 | Codex | Codex | GPT-6 | high | 조회 계약, A | B | src/KeyMan.Core, src/KeyMan.Cli, src/KeyMan.Mcp, tests/RegressionTests, tests/KeyMan.McpTests/Program.cs | 롤백·중복·빈 서비스 선택 | 구현 및 정적 검토 완료 |
| 통합 검토 및 PR | Codex | Codex | GPT-6 | high | B | C | docs, 변경 파일 전체 | diff 검사 및 Windows CI | PR에서 검증 |

공통 조회 계약을 먼저 고정하고 파일 경계에 따라 병렬로 작업한다. 잠금과 클립보드 수명은 실행 순서에 민감해 별도로 검토한다.

## 검증 이력

- CLI 출력에 대한 소스 검사와 독립 검토를 마쳤다. 로컬 환경에 Windows와 .NET SDK가 없어 실제 실행은 PR의 Windows CI에서 확인한다.
- 변경 파일의 공백 및 패치 적용 검사를 수행했다. CI 실행 기록과 최종 통과 여부는 해당 PR의 Verify Windows 검사에서 확인한다.
- [첫 Windows 실행](https://github.com/jaywapp/key-man/actions/runs/50922398138)에서 새 회귀 검사의 바이트 비교가 CS4007로 컴파일되지 않았다. 파일 읽기를 완료한 뒤 비교하도록 분리하고 재검증한다.
