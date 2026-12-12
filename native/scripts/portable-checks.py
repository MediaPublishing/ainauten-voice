#!/usr/bin/env python3
"""Run the same contract cases on CLT-only Macs where Apple XCTest is unavailable.
Assertion adaptation is temporary and lives in ignored artifacts; original XCTest
sources remain usable by full Xcode. No tested production behavior is mocked here.
"""
import argparse, os, pathlib, re, subprocess, sys
root = pathlib.Path(__file__).resolve().parents[1]
available = sorted((root/'Tests/VoiceWisprCoreTests').glob('*.swift'))
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--only', action='append', choices=[p.name for p in available],
                    help='Run one test file; repeat to select several. Default: all contract cases.')
parser.add_argument('--sdk', type=pathlib.Path, help='Compatible installed SDK for CLT-only checks')
parser.add_argument('--scratch-path', type=pathlib.Path, help='Reuse a task-owned SwiftPM build directory')
parser.add_argument('--output', type=pathlib.Path, help='Keep adapted checks and receipts in a task-owned directory')
parser.add_argument('--jobs', type=int, default=4)
args = parser.parse_args()
if args.jobs < 1: parser.error('--jobs must be positive')
sources = [p for p in available if args.only is None or p.name in args.only]
out = args.output.resolve() if args.output else root/'artifacts/portable-checks'
if args.only:
    out = out/('selected-' + '-'.join(p.stem for p in sources))
out.mkdir(parents=True, exist_ok=True)
mapping = {'XCTestCase':'ContractCase', 'XCTAssertEqual':'expectEqual', 'XCTAssertTrue':'expectTrue', 'XCTAssertFalse':'expectFalse', 'XCTAssertNil':'expectNil', 'XCTAssertGreaterThan':'expectGreater', 'XCTAssertLessThan':'expectLess', 'XCTAssertLessThanOrEqual':'expectLessOrEqual', 'XCTAssertThrowsError':'expectThrows', 'XCTUnwrap':'unwrap', 'XCTFail':'fail'}
calls = []
for source in sources:
    text = source.read_text().replace('import XCTest', 'import Foundation')
    cls = re.search(r'final class (\w+): XCTestCase', text).group(1)
    for name, modifiers in re.findall(r'func (test\w+)\(\)\s*([^\{]*)\{', text):
        inv = f'{cls}().{name}()'
        if 'async' in modifiers: inv = 'await ' + inv
        if 'throws' in modifiers: inv = 'try ' + inv
        calls.append(f'        await run("{cls}.{name}") {{ {inv} }}')
    for a,b in mapping.items(): text = re.sub(r'\b'+a+r'\b', b, text)
    (out/source.name).write_text(text)
if not calls:
    parser.error('No contract cases found in selected test files.')
support = '''import Foundation
class ContractCase {}
enum CheckFailure: Error { case unwrapped }
var failures = 0
func fail(_ message: String = "failure", file: StaticString = #filePath, line: UInt = #line) { failures += 1; print("FAIL \\(file):\\(line) \\(message)") }
func expectEqual<T: Equatable>(_ a: T, _ b: T, _ message: String = "", file: StaticString = #filePath, line: UInt = #line) { if a != b { fail("\\(a) != \\(b) \\(message)", file: file, line: line) } }
func expectEqual(_ a: Double, _ b: Double, accuracy: Double, file: StaticString = #filePath, line: UInt = #line) { if abs(a-b) > accuracy { fail("\\(a) != \\(b)", file:file,line:line) } }
func expectTrue(_ x: Bool, _ message: String = "", file: StaticString = #filePath, line: UInt = #line) { if !x { fail(message, file:file,line:line) } }
func expectFalse(_ x: Bool, _ message: String = "", file: StaticString = #filePath, line: UInt = #line) { expectTrue(!x,message,file:file,line:line) }
func expectNil<T>(_ x: T?, file: StaticString = #filePath, line: UInt = #line) { expectTrue(x == nil,file:file,line:line) }
func expectGreater<T: Comparable>(_ a: T, _ b: T, file: StaticString = #filePath, line: UInt = #line) { expectTrue(a > b,file:file,line:line) }
func expectLess<T: Comparable>(_ a: T, _ b: T, file: StaticString = #filePath, line: UInt = #line) { expectTrue(a < b,file:file,line:line) }
func expectLessOrEqual<T: Comparable>(_ a: T, _ b: T, _ message: String = "", file: StaticString = #filePath, line: UInt = #line) { if !(a <= b) { fail(message,file:file,line:line) } }
func expectThrows<T>(_ expression: @autoclosure () throws -> T, _ message: String = "", file: StaticString = #filePath, line: UInt = #line, _ handle: (Error) -> Void = { _ in }) {
    do { _ = try expression(); fail(message.isEmpty ? "expected error" : message,file:file,line:line) }
    catch { handle(error) }
}
func unwrap<T>(_ x: T?, _ message: String = "", file: StaticString = #filePath, line: UInt = #line) throws -> T { guard let x else { fail(message.isEmpty ? "nil" : message,file:file,line:line); throw CheckFailure.unwrapped }; return x }
@MainActor func run(_ name: String, _ body: () async throws -> Void) async { let before = failures; do { try await body() } catch { fail("\\(name): \\(error)") }; print("\\(failures == before ? "PASS" : "FAIL") \\(name)") }
@main struct Checks { @MainActor static func main() async {
'''
(out/'Runner.swift').write_text(support+'\n'.join(calls)+f'\n        print("Executed {len(calls)} contract cases; failures: \\(failures)")\n        exit(failures == 0 ? 0 : 1)\n    }}\n}}\n')
# This adapter links the native SwiftPM object layout below. Swift 6.4 defaults
# to swiftbuild, whose product layout differs; select the matching engine.
scratch = args.scratch_path.resolve() if args.scratch_path else root/'.build'
subprocess.run(['swift','build'] + (['--sdk', str(args.sdk)] if args.sdk else []) + ['--scratch-path', str(scratch), '--build-system','native','--target','VoiceWisprCore','--jobs',str(args.jobs)], cwd=root, check=True)
build = scratch/'arm64-apple-macosx/debug'
module = build/'Modules'
# SwiftPM built the Core in Debug above. Match its conditional compilation in
# the test target; release-only guards need a separate non-Debug Core proof.
cmd = ['xcrun','swiftc','-parse-as-library','-D','DEBUG','-target','arm64-apple-macosx14.0','-I',str(module),'-I',str(root/'Sources/CSQLite'),'-I',str(build/'FastClusterWrapper.build'),'-I',str(build/'MachTaskSelfWrapper.build'),'-F',str(build),'-L',str(build),'-framework','llama','-framework','Accelerate','-framework','CoreML','-framework','AppKit','-framework','AVFoundation','-framework','ApplicationServices','-framework','Security','-framework','Carbon','-lsqlite3','-lc++','-Xlinker','-rpath','-Xlinker',str(build)]
if args.sdk: cmd += ['-sdk', str(args.sdk)]
for target in ['FastClusterWrapper', 'MachTaskSelfWrapper']:
    cmd += ['-Xcc', '-fmodule-map-file=' + str(scratch/'checkouts/FluidAudio/Sources'/target/'include/module.modulemap')]
    cmd += ['-Xcc', '-I'+str(scratch/'checkouts/FluidAudio/Sources'/target/'include')]
objects=[]
for target in ['VoiceWisprCore.build','FluidAudio.build','FastClusterWrapper.build','MachTaskSelfWrapper.build']:
    objects += [str(p) for p in (build/target).glob('*.o')]
cmd += objects + [str(out/p.name) for p in sources] + [str(out/'Runner.swift')] + ['-o',str(out/'VoiceWisprChecks')]
result = subprocess.run(cmd,cwd=root)
if result.returncode: raise SystemExit(result.returncode)
subprocess.run([str(out/'VoiceWisprChecks')],cwd=root,check=True,env={**os.environ, 'VOICE_TEST_PYTHON': sys.executable})
