#!/usr/bin/env bash
# Copyright (c) Alibaba, Inc. and its affiliates.
#
# DashScope 语音 SDK for .NET —— 离线交付包发布脚本
#
# 产物（一个目录 + 一个 zip）：
#   packages/<PackageId>.<ver>.nupkg  API 包（PackageId 见 csproj，当前 DashScope.Audio）
#   sdk/<tfm>/DashScope.dll|.xml     无 NuGet 环境时的手工引用素材
#   demo/                            示例工程源码（ProjectReference 已改写为 PackageReference）
#   usage.md                         接入说明（版本号/提交号由本脚本填充）
#   SHA256SUMS.txt                   全量校验值
#
# 每一步都是硬门禁：不达标就退出，不会产出一个"看起来成功"的包。
# 兼容 macOS 自带 bash 3.2 与 Linux。
#
set -Eeuo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="${REPO}/dist"
NEW_VERSION=""
ALLOW_DIRTY=0
SKIP_TESTS=0
REAL_CHECK=0
SHARED_CACHE=0
TOTAL=13

cd "${REPO}"

usage() {
  cat <<'EOF'
用法: scripts/release.sh [选项]

  --version X.Y.Z    写入 csproj 的 <Version>（写完必须提交再重跑，否则包内版本戳指向旧提交）
  --out DIR          输出目录（默认 <repo>/dist）
  --skip-tests       跳过测试（仅调试用）
  --allow-dirty      允许工作区有未提交改动（包内 commit 戳会与实际代码不符，慎用）
  --shared-cache     彩排改用本机真实 NuGet 缓存（默认用隔离缓存，只种入 SDK 框架包）
  --real-check       额外用交付包里的 demo 做一次真机闭环（需联网与 DASHSCOPE_API_KEY）
  -h, --help         本帮助

退出码：0 成功；非 0 表示某一步门禁没过，产物不可用。
EOF
}

step() { printf '\n\033[1m[%2d/%d] %s\033[0m\n' "$1" "${TOTAL}" "$2"; }
die()  { printf '\n\033[31m发布失败：%s\033[0m\n' "$1" >&2; exit 1; }
size() { wc -c < "$1" | tr -d ' '; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)      NEW_VERSION="${2:?--version 需要参数}"; shift 2 ;;
    --out)          OUT="${2:?--out 需要参数}"; shift 2 ;;
    --skip-tests)   SKIP_TESTS=1; shift ;;
    --allow-dirty)  ALLOW_DIRTY=1; shift ;;
    --shared-cache) SHARED_CACHE=1; shift ;;
    --real-check)   REAL_CHECK=1; shift ;;
    -h|--help)      usage; exit 0 ;;
    *) echo "未知选项: $1" >&2; usage; exit 2 ;;
  esac
done

[[ -n "${OUT}" && "${OUT}" != "/" && "${OUT}" != "${REPO}" ]] || die "输出目录不安全: '${OUT}'"
mkdir -p "${OUT}"
OUT="$(cd "${OUT}" && pwd)"

# ---------------------------------------------------------------- 0. 环境
step 0 "环境检查"
command -v dotnet  >/dev/null || die "找不到 dotnet（若装在 ~/.dotnet：export PATH=\"\$HOME/.dotnet:\$PATH\"）"
command -v git     >/dev/null || die "找不到 git"
command -v python3 >/dev/null || die "找不到 python3（包内容审计需要）"
command -v zip     >/dev/null || die "找不到 zip"
command -v unzip   >/dev/null || die "找不到 unzip（第 12 步要从 zip 复验）"
git rev-parse --is-inside-work-tree >/dev/null 2>&1 || die "${REPO} 不是 git 仓库，包内无法记录来源提交"
[[ -f src/DashScope/DashScope.csproj ]] || die "请在 SDK 仓库根目录运行本脚本"
printf '  dotnet %s / %s\n' "$(dotnet --version)" "$(uname -sm)"

# ---------------------------------------------------------------- 1. 版本
step 1 "版本号"
if [[ -n "${NEW_VERSION}" ]]; then
  [[ "${NEW_VERSION}" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.]+)?$ ]] || die "版本号不符合 SemVer: ${NEW_VERSION}"
  python3 - "${NEW_VERSION}" <<'PY'
import re, sys
p, v = 'src/DashScope/DashScope.csproj', sys.argv[1]
s = open(p).read()
if re.search(r'<Version>%s</Version>' % re.escape(v), s):
    print('  csproj 已是 %s' % v); sys.exit(0)
assert '<Version>' in s, 'csproj 里没有 <Version>，版本来源需要重建'
open(p, 'w').write(re.sub(r'<Version>[^<]*</Version>', '<Version>%s</Version>' % v, s, count=1))
print('  已写入 %s -> <Version>%s</Version>' % (p, v))
PY
fi
VERSION="$(python3 -c 'import xml.etree.ElementTree as ET; print(ET.parse("src/DashScope/DashScope.csproj").getroot().find("PropertyGroup/Version").text)')"
[[ -n "${VERSION}" ]] || die "读不到 csproj 的 <Version>"
TFMS="$(python3 -c 'import xml.etree.ElementTree as ET; print(ET.parse("src/DashScope/DashScope.csproj").getroot().find("PropertyGroup/TargetFrameworks").text)')"
# 包 id 与程序集名都只认 csproj，避免脚本与工程两处写死。改包名（PackageId）不动
# 程序集名（AssemblyName），客户的 using DashScope; 与 sdk/ 里的 dll 名不受影响。
PACKAGE_ID="$(python3 -c 'import xml.etree.ElementTree as ET; e=ET.parse("src/DashScope/DashScope.csproj").getroot().find("PropertyGroup/PackageId"); print(e.text if e is not None else "")')"
ASSEMBLY="$(python3 -c 'import xml.etree.ElementTree as ET; print(ET.parse("src/DashScope/DashScope.csproj").getroot().find("PropertyGroup/AssemblyName").text)')"
[[ -n "${PACKAGE_ID}" ]] || die "csproj 缺少 <PackageId>（包 id 的唯一来源）"
[[ -n "${ASSEMBLY}" ]] || die "csproj 缺少 <AssemblyName>"
# NuGet 解包目录用的是小写包 id，缓存路径校验要按这个拼
PACKAGE_ID_LOWER="$(printf '%s' "${PACKAGE_ID}" | tr 'A-Z' 'a-z')"
printf '  发布版本 %s / 包 id %s / 程序集 %s / 目标框架 %s\n' "${VERSION}" "${PACKAGE_ID}" "${ASSEMBLY}" "${TFMS}"
BUNDLE="${OUT}/${PACKAGE_ID}-${VERSION}"

# ---------------------------------------------------------------- 2. 工作区必须干净
step 2 "工作区状态"
if [[ -n "$(git status --porcelain)" ]]; then
  git status --short | sed 's/^/  /'
  [[ "${ALLOW_DIRTY}" == 1 ]] || die "有未提交改动：包内 AssemblyInformationalVersion 会记成当前 HEAD，与实际代码不一致。提交后重跑，或明确加 --allow-dirty"
  echo "  ⚠ 已允许脏工作区：commit 戳 $(git rev-parse --short HEAD) 不含上述改动"
fi
HEAD_SHA="$(git rev-parse HEAD)"
echo "  HEAD ${HEAD_SHA}"

# ---------------------------------------------------------------- 3. 缓存提示
step 3 "本机 NuGet 缓存"
CACHE="${NUGET_PACKAGES:-$HOME/.nuget/packages}/${PACKAGE_ID_LOWER}/${VERSION}"
if [[ -d "${CACHE}" ]]; then
  echo "  ⚠ 本机缓存已有 ${PACKAGE_ID_LOWER}/${VERSION}（多为此前验证留下）。对客户来说同版本号不会"
  echo "    重新解包，可能命中旧包；正式上架请升版本号。本步不拦截，真正的保证在第 10/12 步："
  echo "    彩排用隔离缓存，解出来的包必须与本次交付包逐字节一致。"
else
  echo "  无 ${VERSION} 的历史包"
fi

# ---------------------------------------------------------------- 4. 清理 + 构建
step 4 "清理并构建 Release（双目标、警告即失败）"
for p in src/DashScope tests/DashScope.Tests samples/DashScope.Cli; do rm -rf "${p}/bin" "${p}/obj"; done
dotnet build -c Release --no-incremental -warnaserror -p:ContinuousIntegrationBuild=true -v q --nologo \
  || die "构建失败或存在警告"
TFM_LIST=()
for tfm in ${TFMS//;/ }; do
  [[ -f "src/DashScope/bin/Release/${tfm}/${ASSEMBLY}.dll" ]] || die "缺少 ${tfm} 产物"
  TFM_LIST+=("${tfm}")
  printf '  %-8s %s 字节\n' "${tfm}" "$(size "src/DashScope/bin/Release/${tfm}/${ASSEMBLY}.dll")"
done
[[ ${#TFM_LIST[@]} -ge 1 ]] || die "没有识别出任何目标框架"

# ---------------------------------------------------------------- 5. 测试
step 5 "离线测试（不需要 Key、不访问外网）"
if [[ "${SKIP_TESTS}" == 1 ]]; then
  echo "  ⚠ 已跳过测试"
else
  TEST_LOG="${OUT}/last-test.log"
  if dotnet test -c Release -v q --nologo 2>&1 | tee "${TEST_LOG}" >/dev/null; then
    for tfm in "${TFM_LIST[@]}"; do
      # 中英文输出都要能解析（测试主机的本地化随机器变）
      n="$(awk -v t="(${tfm})" 'index($0,t)&&/DashScope.Tests.dll/{if(match($0,/(通过|Passed):[ ]*[0-9]+/)){print substr($0,RSTART,RLENGTH)}}' "${TEST_LOG}" | grep -oE '[0-9]+' | head -1)"
      [[ -n "${n:-}" && "${n}" -gt 0 ]] || die "${tfm} 未能解析出通过的用例数（详见 ${TEST_LOG}）"
      printf '  %-8s %s 个用例通过\n' "${tfm}" "${n}"
    done
  else
    tail -30 "${TEST_LOG}"; die "测试未全部通过"
  fi
fi

# ---------------------------------------------------------------- 6. 只打 SDK
step 6 "打包（只打 SDK）"
PKG_DIR="${BUNDLE}/packages"
rm -rf "${BUNDLE}"
mkdir -p "${PKG_DIR}"
dotnet pack src/DashScope/DashScope.csproj -c Release -v q --nologo -o "${PKG_DIR}" || die "pack 失败"
NUPKG_COUNT=$(find "${PKG_DIR}" -maxdepth 1 -name '*.nupkg' | wc -l | tr -d ' ')
[[ "${NUPKG_COUNT}" == "1" ]] || die "包目录应有且仅有 1 个 nupkg，实际 ${NUPKG_COUNT}：$(find "${PKG_DIR}" -maxdepth 1 -name '*.nupkg' -exec basename {} \; | paste -sd, -)"
NUPKG="$(find "${PKG_DIR}" -maxdepth 1 -name '*.nupkg' | head -1)"
[[ "$(basename "${NUPKG}")" == "${PACKAGE_ID}.${VERSION}.nupkg" ]] || die "包文件名异常：$(basename "${NUPKG}")"
echo "  $(basename "${NUPKG}")  $(size "${NUPKG}") 字节"

# ---------------------------------------------------------------- 7. 包内容审计
step 7 "包内容审计"
python3 - "${NUPKG}" "${VERSION}" "${HEAD_SHA}" "${TFMS}" "${PACKAGE_ID}" "${ASSEMBLY}" <<'PY' || die "包内容审计不通过"
import re, sys, zipfile, hashlib
pkg, version, head, tfms_arg, package_id, assembly = sys.argv[1:7]
tfms = tfms_arg.split(';')
z = zipfile.ZipFile(pkg)
names = sorted(z.namelist())

def appears(blob, text):
    # 字符串字面量在 #US 堆里是 UTF-16，类型名/特性参数在 #Strings 堆里是 UTF-8，
    # 两种编码都要查，否则负向断言等于空跑
    return text.encode() in blob or text.encode('utf-16-le') in blob

def find_stamp(blob, version):
    for enc in ('utf-8', 'utf-16-le'):
        m = re.search((re.escape(version) + r'\+([0-9a-f]{40})(-dirty)?').encode(enc), blob)
        if m:
            return m, m.group(1).decode(enc)
    return None, None

expect = sorted(['[Content_Types].xml', '_rels/.rels', '%s.nuspec' % package_id,
                 'package/services/metadata/core-properties/nuget.psmdcp']
                + ['lib/%s/%s.%s' % (t, assembly, e) for t in tfms for e in ('dll', 'xml')])
assert names == expect, '包内条目不符：%s' % names
print('  条目 %d 项，与预期完全一致（无源码、无测试、无原生库、无 pdb）' % len(names))

nuspec = z.read('%s.nuspec' % package_id).decode('utf-8')
assert ('<id>%s</id>' % package_id) in nuspec, 'nuspec 里的包 id 与 csproj <PackageId> 不一致'
# 程序集名不单独断言：上面的条目白名单已经要求 lib/<tfm>/<assembly>.dll 逐字存在
print('  包 id %s；程序集与命名空间仍为 %s（改包名不影响 using 语句）' % (package_id, assembly))
assert re.search(r'<version>%s</version>' % re.escape(version), nuspec), 'nuspec 版本与 csproj 不一致'
groups = sorted(set(re.findall(r'<group targetFramework="([^"]*)"', nuspec)))
assert groups == sorted(tfms), '依赖组目标框架不符：%s' % groups
assert '<dependency' not in nuspec, '依赖组非空——纯托管 SDK 不应携带任何 NuGet 依赖'
print('  依赖组 %s 均为空（零传递依赖）' % groups)

blobs = {}
for t in tfms:
    b = z.read('lib/%s/%s.dll' % (t, assembly))
    blobs[t] = b
    for bad in ('xunit', 'sk-test', 'MiniWebSocket', 'ProtocolFlowTests', 'DashScope.Tests.csproj'):
        assert not appears(b, bad), '%s 的 dll 出现测试产物痕迹 %r' % (t, bad)
    m, commit = find_stamp(b, version)
    assert m, '%s 的 dll 里找不到 <版本>+<提交> 形式的版本戳' % t
    assert commit == head, '%s 记录提交 %s，与 HEAD %s 不符' % (t, commit[:7], head[:7])
    assert appears(b, 'csharp-sdk/'), '%s 的 dll 里找不到 SDK 身份头取值' % t
if len(blobs) > 1:
    digests = {hashlib.sha256(v).hexdigest() for v in blobs.values()}
    assert len(digests) == len(blobs), '多目标的两份 dll 字节相同——没有真正分别编译'
xmls = [z.read('lib/%s/%s.xml' % (t, assembly)) for t in tfms]
assert all(x == xmls[0] for x in xmls), '各目标的 XML 文档应当一致'
print('  版本戳 %s+%s；各目标 dll 分别编译、XML 一致' % (version, head[:7]))
PY

# ---------------------------------------------------------------- 8. 组装交付目录
step 8 "组装交付目录"
mkdir -p "${BUNDLE}/demo"
for tfm in "${TFM_LIST[@]}"; do mkdir -p "${BUNDLE}/sdk/${tfm}"; done
for tfm in "${TFM_LIST[@]}"; do
  cp "src/DashScope/bin/Release/${tfm}/${ASSEMBLY}.dll" "src/DashScope/bin/Release/${tfm}/${ASSEMBLY}.xml" "${BUNDLE}/sdk/${tfm}/"
done
# 示例源码只取已提交内容，天然排除 bin/obj 与未提交改动
git archive --format=tar HEAD samples/DashScope.Cli | tar -x -C "${BUNDLE}/demo" --strip-components=1
[[ -f "${BUNDLE}/demo/DashScope.Cli/Program.cs" ]] || die "示例源码解出失败"
python3 - "${VERSION}" "${BUNDLE}" "${PACKAGE_ID}" <<'PY' || die "示例工程改写失败"
import re, sys, pathlib
version, bundle, package_id = sys.argv[1], pathlib.Path(sys.argv[2]), sys.argv[3]
p = bundle / 'demo/DashScope.Cli/DashScope.Cli.csproj'
s = p.read_text()
s2 = re.sub(r'<ItemGroup>\s*<ProjectReference[^>]*/>\s*</ItemGroup>',
            '<ItemGroup>\n    <!-- 交付包场景：走 packages/ 里的 nupkg，不再引用源码工程 -->\n'
            '    <PackageReference Include="%s" Version="%s" />\n  </ItemGroup>' % (package_id, version),
            s, count=1)
assert s2 != s and 'ProjectReference' not in s2, '示例工程里没找到 ProjectReference，改写规则需要更新'
p.write_text(s2)
(bundle / 'demo/DashScope.slnx').write_text('''<Solution>
  <!-- 客户直接打开这一个文件即可 -->
  <Project Path="DashScope.Cli/DashScope.Cli.csproj" />
</Solution>
''')
(bundle / 'demo/nuget.config').write_text('''<?xml version="1.0" encoding="utf-8"?>
<!-- 离线还原：只允许用交付包里的 packages/；<clear/> 之后没有别的源，
     任何一次外网访问都会直接失败，所以"能还原成功"本身就是离线自足的证明 -->
<configuration>
  <packageSources>
    <clear />
    <add key="dashscope-offline" value="../packages" />
  </packageSources>
</configuration>
''')
print('  demo 已改为引用 %s %s，附 DashScope.slnx 与只指本地源的 nuget.config' % (package_id, version))
PY
python3 - "${VERSION}" "${HEAD_SHA}" "${BUNDLE}" "${PACKAGE_ID}" "${PACKAGE_ID_LOWER}" "${ASSEMBLY}" <<'PY' || die "usage.md 填充失败"
import sys, datetime, pathlib, re
version, head, bundle = sys.argv[1], sys.argv[2], pathlib.Path(sys.argv[3])
package_id, package_id_lower, assembly = sys.argv[4:7]
s = pathlib.Path('usage.md').read_text()
for k, v in (('{{VERSION}}', version), ('{{COMMIT}}', head[:7]),
             ('{{DATE}}', datetime.date.today().isoformat()),
             ('{{PACKAGE_ID}}', package_id), ('{{PACKAGE_ID_LOWER}}', package_id_lower),
             ('{{ASSEMBLY}}', assembly)):
    s = s.replace(k, v)
leftover = sorted(set(re.findall(r'\{\{[A-Z_]+\}\}', s)))
assert not leftover, 'usage.md 还有未替换的占位符：%s' % leftover
(bundle / 'usage.md').write_text(s)
print('  usage.md 已填充 版本 %s / 提交 %s / 日期' % (version, head[:7]))
PY

# ---------------------------------------------------------------- 彩排函数
# 给一个交付目录（含 packages/ 与 demo/），在与本机隔离的 NuGet 缓存里只靠包内的
# packages/ 完成 restore + build + 启动。第 10 步验交付目录，第 12 步用同一个函数验
# 真正交到客户手里的 zip，两条路都必须过。
#
# 陷阱一：不要写成 `env NUGET_PACKAGES=... cd DIR && dotnet ...`。/usr/bin/cd 是个独立
# 小程序，只在它自己的进程里换目录并返回 0，dotnet 会留在原目录执行——结果是彩排编译了
# 别的项目，返回码全绿却什么都没验证（本机实测踩过，交付目录里连 obj 都没生成）。
# 陷阱二：缓存必须隔离。用本机缓存时，同版本号的旧包不会重新解包，"验证通过"可能验证
# 的是上一个包，所以这里只种入 .NET SDK 自身的框架引用包，本包只能来自交付目录的 packages/。
rehearse() {
    REHEARSE_BUNDLE="$1"; REHEARSE_LABEL="$2"
    GP="${OUT}/gp-rehearsal"
    rm -rf "${GP}"; mkdir -p "${GP}"
    SEEDED=0
    for d in "${NUGET_PACKAGES:-$HOME/.nuget/packages}"/microsoft.*.app* \
             "${NUGET_PACKAGES:-$HOME/.nuget/packages}"/microsoft.netcore.app.host.*; do
      [[ -d "${d}" ]] || continue
      if [[ -d "${GP}/$(basename "${d}")" ]]; then continue; fi
      cp -Rc "${d}" "${GP}/" 2>/dev/null || cp -R "${d}" "${GP}/" || continue
      SEEDED=$((SEEDED + 1))
    done
    USE_ISOLATED=1
    if [[ "${SHARED_CACHE}" == 1 || "${SEEDED}" == 0 ]]; then USE_ISOLATED=0; fi
    if [[ "${USE_ISOLATED}" == 1 ]]; then
      printf '  %s：隔离缓存（种入 %d 个 SDK 框架包，不含 %s）\n' "${REHEARSE_LABEL}" "${SEEDED}" "${PACKAGE_ID}"
    else
      printf '  %s：使用本机缓存（--shared-cache，或本机没有可种的框架包）\n' "${REHEARSE_LABEL}"
    fi

    (
      cd "${REHEARSE_BUNDLE}/demo" || exit 1
      if [[ "${USE_ISOLATED}" == 1 ]]; then export NUGET_PACKAGES="${GP}"; fi
      dotnet restore -v q --nologo && dotnet build -c Release --no-restore -v q --nologo
    ) > "${OUT}/rehearsal.log" 2>&1 \
      || { tail -20 "${OUT}/rehearsal.log"; die "${REHEARSE_LABEL}：示例无法只靠包还原并编译，客户离线集成会失败"; }

    # 彩排必须真的跑在这个交付目录里，且用到的程序集逐字节来自本次交付的 nupkg
    python3 - "${REHEARSE_BUNDLE}" "${VERSION}" "${TFMS}" "${PACKAGE_ID}" "${PACKAGE_ID_LOWER}" "${ASSEMBLY}" <<'PY' || die "${REHEARSE_LABEL}：包来源校验失败"
import json, pathlib, sys, zipfile, hashlib
bundle, version, tfms = pathlib.Path(sys.argv[1]), sys.argv[2], sys.argv[3].split(';')
package_id, package_id_lower, assembly = sys.argv[4:7]
proj = bundle / 'demo/DashScope.Cli'
af = proj / 'obj/project.assets.json'
assert af.is_file(), '交付目录里的 demo 没有生成 project.assets.json：彩排没跑在这个目录上'
assets = json.loads(af.read_text())
libs = sorted(assets['libraries'])
assert libs == ['%s/%s' % (package_id, version)], \
       'demo 还原出的依赖应当有且仅有本版本的 %s，实际 %s' % (package_id, libs)
nupkg = zipfile.ZipFile(str(bundle / ('packages/%s.%s.nupkg' % (package_id, version))))
feeds = [pathlib.Path(f) for f in assets['packageFolders']]
for t in tfms:
    inner = nupkg.read('lib/%s/%s.dll' % (t, assembly))
    want = hashlib.sha256(inner).hexdigest()
    rel = (package_id_lower, version, 'lib', t, '%s.dll' % assembly)
    unpacked = [p for p in (f.joinpath(*rel) for f in feeds) if p.is_file()]
    assert unpacked, '缓存里没有解出 %s 的 %s.dll（查找：%s）' % (t, assembly, [str(f.joinpath(*rel)) for f in feeds])
    assert hashlib.sha256(unpacked[0].read_bytes()).hexdigest() == want, \
        '解包的 %s dll 与交付包内不一致：命中了同版本旧包' % t
    built = proj / 'bin/Release' / t / ('%s.dll' % assembly)
    assert built.is_file(), 'demo 输出目录缺少 %s/%s.dll，包依赖没被真正消费' % (t, assembly)
    assert hashlib.sha256(built.read_bytes()).hexdigest() == want, 'demo 编译用的 %s dll 不是包内那一份' % t
print('  依赖有且仅有 %s/%s；缓存解包与 demo 编译产物均与交付包逐字节一致' % (package_id, version))
PY

    for tfm in "${TFM_LIST[@]}"; do
      exe="${REHEARSE_BUNDLE}/demo/DashScope.Cli/bin/Release/${tfm}/DashScope.Cli.dll"
      [[ -f "${exe}" ]] || die "示例未产出 ${tfm} 可执行体"
      out="$(dotnet "${exe}" --help 2>&1)" || { echo "${out}"; die "示例 --help 退出非零"; }
      grep -qE "asr|tts|chat" <<<"${out}" || die "示例 --help 输出异常"
      printf '  %-8s 离线还原 + 编译 + 启动通过\n' "${tfm}"
    done

    # 构建产物绝不留在交付目录里；隔离缓存由脚本末尾统一清理
    rm -rf "${REHEARSE_BUNDLE}/demo/DashScope.Cli/bin" "${REHEARSE_BUNDLE}/demo/DashScope.Cli/obj" \
           "${REHEARSE_BUNDLE}/demo/bin" "${REHEARSE_BUNDLE}/demo/obj"
}

# ---------------------------------------------------------------- 9. usage.md 样例编译
step 9 "文档样例编译（usage.md 每个 csharp 块）"
# 文档样例是客户最先抄的东西：成员名、using / await using、参数名写错，只有对着交付
# 出去的 dll 真编译一遍才能发现。这里用的就是交付目录里的 usage.md 与 sdk/ 里的 dll，
# 验的是交付物本身，不是仓库草稿。
python3 scripts/usage_samples.py \
  --usage-md "${BUNDLE}/usage.md" \
  --dll "${BUNDLE}/sdk/${TFM_LIST[0]}/${ASSEMBLY}.dll" \
  --tfm "${TFM_LIST[0]}" || die "usage.md 里的样例编译不过，客户照抄就会失败"

# ---------------------------------------------------------------- 10. 离线集成彩排
step 10 "离线集成彩排（交付目录）"
rehearse "${BUNDLE}" "交付目录"

# ---------------------------------------------------------------- 11. 可选真机闭环
step 11 "真机闭环"
if [[ "${REAL_CHECK}" == 1 ]]; then
  [[ -n "${DASHSCOPE_API_KEY:-}" ]] || die "--real-check 需要 DASHSCOPE_API_KEY"
  W="${OUT}/closedloop"; rm -rf "${W}"; mkdir -p "${W}"
  (
    cd "${BUNDLE}/demo" || exit 1
    if [[ "${USE_ISOLATED}" == 1 ]]; then export NUGET_PACKAGES="${GP}"; fi
    dotnet restore -v q --nologo >/dev/null 2>&1
    dotnet build -c Release --no-restore -v q --nologo >/dev/null 2>&1
    DLL=DashScope.Cli/bin/Release/${TFM_LIST[0]}/DashScope.Cli.dll
    [[ -f "${DLL}" ]] || { echo "  交付 demo 编译失败，见 ${OUT}/rehearsal.log"; exit 1; }
    # 不显式传 --model/--voice：让这一步跑在 SDK 与示例的默认值上（八项能力里六项都落在
    # qwen-audio-3.1 线上，合成音色 longanfengyue_v3.1；Live 默认 4.0 前台 + yunshu）。默认模型或默认音色一旦被改坏
    # （跨线音色服务端只报 Engine error [411]/[418] 或 Unsupported voice，客户端参数校验拦不住），这一步就会红，
    # 而不是等客户发现。
    dotnet "${DLL}" tts --text "发布自检。" --sample-rate 16000 --format pcm \
      --output "${W}/a.pcm" > "${W}/tts.log" 2>&1
    dotnet "${DLL}" asr --audio "${W}/a.pcm" > "${W}/asr.log" 2>&1
    # 对话与翻译复用同一段合成音频，跑交付 demo 的默认模型与默认收尾顺序。
    # 这两条是真机专属门禁：收尾顺序一旦被改回「推完立刻 finish」，服务端就会在
    # session.finish 之后停止下发，下行直接 0 字节（实测），离线测试完全看不出来。
    dotnet "${DLL}" chat --audio "${W}/a.pcm" --output "${W}/chat.pcm" > "${W}/chat.log" 2>&1
    dotnet "${DLL}" translate --audio "${W}/a.pcm" --output "${W}/tr.pcm" > "${W}/tr.log" 2>&1
    # Live 全双工方言（20 篇文档的核心承诺）：上行合成问句，收前台字幕与 24k 应答。
    # session.closed 是终态回执——通道一旦被改回「只认 session.finished」，这一步会挂红；
    # 服务端发完 session.closed 不关 TCP（实测），SDK 不主动断开就会挂满 StopTimeout。
    # 素材用真实问句而非「发布自检。」：实测 4.0 前端对陈述句可能整轮不开口（只出输入转写），
    # 门禁要盯的是「问句拿到语音回答」这条链路。默认 4.0 前端（duplex）与 3.1 前端（server_vad）都要过。
    dotnet "${DLL}" tts --text "请用一句话介绍百炼平台。" --sample-rate 16000 --format pcm \
      --output "${W}/q.pcm" > "${W}/tts_q.log" 2>&1
    dotnet "${DLL}" live --audio "${W}/q.pcm" --output "${W}/live.pcm" > "${W}/live.log" 2>&1
    dotnet "${DLL}" live --audio "${W}/q.pcm" --front qwen-audio-3.1-realtime-flash \
      --output "${W}/live31.pcm" > "${W}/live31.log" 2>&1
    # 24k 应答回转写：验证「字幕对应的是真语音」这一文档承诺（24k 素材必须显式 --sample-rate 24000）。
    dotnet "${DLL}" asr --audio "${W}/live.pcm" --sample-rate 24000 \
      --model fun-asr-realtime > "${W}/live_asr.log" 2>&1
    # 实时识别的 3.1 两型各跑一次：-message 默认只出定稿、--intermediate 1 才出中间结果，
    # 这两条是 usage.md「支持的模型」与「使用限制」的书面承诺。同时校定稿条数必须正好 1 条：尾静音一旦被写成
    # 「800ms 整块发 40 次」（等于推 32 秒静音），-message 就会多吐空文本定稿，
    # 客户看到的是「识别出一堆空句」，按音频时长还多计了费。
    dotnet "${DLL}" asr --audio "${W}/a.pcm" --model qwen-audio-3.1-asr-flash-message > "${W}/msg.log" 2>&1
    dotnet "${DLL}" asr --audio "${W}/a.pcm" --model qwen-audio-3.1-asr-flash-message \
      --intermediate 1 > "${W}/msg_int.log" 2>&1
    # usage.md「支持的模型」还列了两个老模型名，一并真机点名：它们只校「出非空定稿」，
    # 不校文本 —— paraformer-realtime-v2 会把「百炼」写成「百练」，硬比文本只会变噪音。
    dotnet "${DLL}" asr --audio "${W}/a.pcm" --model fun-asr-realtime > "${W}/legacy_funasr.log" 2>&1
    dotnet "${DLL}" asr --audio "${W}/a.pcm" --model paraformer-realtime-v2 > "${W}/legacy_paraformer.log" 2>&1
    # 8kHz 那条单独造素材：文档承诺 *-8k-* 配 --sample-rate 8000 可用，就真拿 8k 音频跑。
    dotnet "${DLL}" tts --text "发布自检。" --sample-rate 8000 --format pcm \
      --output "${W}/a8.pcm" > "${W}/tts8k.log" 2>&1
    dotnet "${DLL}" asr --audio "${W}/a8.pcm" --sample-rate 8000 \
      --model fun-asr-flash-8k-realtime > "${W}/asr8k.log" 2>&1
    # 合成线的 plus 档与 cosyvoice 线：音色线一旦配错，服务端只报 Engine error [411]/[418]，
    # 客户端拦不住，只能在这里红。
    # 合成面全部走「不给 --voice」的默认路径，逐个点名。
    # 默认音色是一张按型号写的表，表错一格 demo 就交回 0 字节音频 —— 这次
    # qwen-audio-3.0-tts-plus 与 cosyvoice-v3-plus 就是这么挂的，而显式传 --voice
    # 的用例永远碰不到这条路径。名字直接从 demo 的清单取，避免门禁与表两处漂移。
    TTS_LIST=$(dotnet "${DLL}" models --face tts --names-only)
    [[ -n "${TTS_LIST}" ]] || { echo "  ✗ models --names-only 返回空名单"; exit 1; }
    ti=0
    for tm in ${TTS_LIST}; do
      ti=$((ti + 1))
      dotnet "${DLL}" tts --text "发布自检。" --model "${tm}" \
        --sample-rate 16000 --format pcm --output "${W}/ttsdef${ti}.pcm" \
        > "${W}/ttsdef${ti}.log" 2>&1 || true
    done
    echo "  合成面默认音色逐个点名：${ti} 个型号" > "${W}/ttsdef_count.txt"
    # 文件转写两个面：Flash 用刚合成的本地 pcm，异步用官方样例 URL（paraformer-v2 也在清单里，
    # 它与 fun-asr 报文相同但代际不同，值得单独点名）。
    dotnet "${DLL}" flash --audio "${W}/a.pcm" --format pcm --sample-rate 16000 > "${W}/flash.log" 2>&1
    # fun-asr 族平台在册 6 个，逐个点名（与 GET /api/v1/models 一一对应）：
    # 实时面 4 个已被上面的 legacy_funasr / asr8k / snap_* 覆盖，这里补文件面两个。
    dotnet "${DLL}" filetrans --file-url \
      "https://dashscope.oss-cn-beijing.aliyuncs.com/samples/audio/paraformer/hello_world_female2.wav" \
      --model fun-asr > "${W}/ft_funasr.log" 2>&1
    dotnet "${DLL}" flash --audio \
      "https://dashscope.oss-cn-beijing.aliyuncs.com/samples/audio/paraformer/hello_world_female2.wav" \
      --model fun-asr-flash-2026-06-15 > "${W}/fl_funasrflash.log" 2>&1
    dotnet "${DLL}" filetrans --file-url \
      "https://dashscope.oss-cn-beijing.aliyuncs.com/samples/audio/paraformer/hello_world_female2.wav" \
      --model paraformer-v2 > "${W}/filetrans.log" 2>&1
    # 快照名与新增形态：文档既然按平台清单写了它们在售，就让门禁自己复核。
    #  - fun-asr-realtime-2026-02-28 / 8k 快照：与裸名同协议，必须出非空定稿
    #  - qwen3.8-livetranslate：必须显式音色才通（默认 Chelsie 已被服务端拒），demo 要能兜住
    #  - qwen-audio-3.1-tts-next：Audiogen，实测常不回 task-finished，所以判据是「拿到音频」
    dotnet "${DLL}" asr --audio "${W}/a.pcm" --model fun-asr-realtime-2026-02-28 > "${W}/snap_funasr.log" 2>&1
    dotnet "${DLL}" asr --audio "${W}/a8.pcm" --sample-rate 8000 \
      --model fun-asr-flash-8k-realtime-2026-01-28 > "${W}/snap_8k.log" 2>&1
    dotnet "${DLL}" translate --audio "${W}/a.pcm" --output "${W}/tr38.pcm" --source zh --target en \
      --model qwen3.8-livetranslate-flash-realtime > "${W}/tr38.log" 2>&1
    dotnet "${DLL}" tts --model qwen-audio-3.1-tts-next --text "发布自检。" --stop-timeout 90 \
      --sample-rate 16000 --format pcm --output "${W}/next.pcm" > "${W}/tts_next.log" 2>&1 || true
    # Sambert 单发方言（14 篇文档的核心承诺）：不给 --model 跑默认值；名单逐个点名
    # （外文发音人给英文文本）；wav 头回读校验「声明的采样率真的落到产物里」。
    dotnet "${DLL}" sambert --text "发布自检。" --sample-rate 16000 --format wav \
      --output "${W}/sambert.wav" > "${W}/sambert.log" 2>&1
    SB_LIST=$(dotnet "${DLL}" models --face sambert --names-only)
    si=0
    for sm in ${SB_LIST}; do
      si=$((si + 1))
      case "${sm}" in
        sambert-beth*|sambert-brian*) sbtext="The release check is fine." ;;
        *) sbtext="发布自检。" ;;
      esac
      dotnet "${DLL}" sambert --model "${sm}" --text "${sbtext}" --sample-rate 16000 \
        --format pcm --output "${W}/sambert${si}.pcm" > "${W}/sambert${si}.log" 2>&1 || true
    done
    # 本地护栏：拿 duplex 方言误调 sambert-*，必须在建连前就被 tts 命令拦下
    dotnet "${DLL}" tts --model sambert-zhichu-v1 --text "发布自检。" \
      --output "${W}/sbmisuse.pcm" > "${W}/sbmisuse.log" 2>&1 || true
    # omni 家族：收尾是 CloseOnly（发了 session.finish 反而会被服务端判 Invalid value），
    # 音色表也自成一族 —— qwen3.8-omni 不给 voice 就直接失败，所以这里故意「不给 --voice」，
    # 让 demo 的按模型兜底（Tina）自己证明有效。用快照名而非基名：基名实测偶发不起本轮。
    dotnet "${DLL}" chat --audio "${W}/a.pcm" --output "${W}/omni35.pcm" \
      --model qwen3.5-omni-plus-realtime-2026-03-15 > "${W}/omni35.log" 2>&1
    dotnet "${DLL}" chat --audio "${W}/a.pcm" --output "${W}/omni38.pcm" \
      --model qwen3.8-omni-flash-realtime > "${W}/omni38.log" 2>&1
    # 交付 demo 的自我承诺之一：用法错误只给一行提示、不甩堆栈（客户拼错路径是最常见的操作）。
    # 这一格是回归闸：File.OpenRead 曾经把 FileNotFoundException 直接漏到 Main 之外，
    # 一整屏堆栈看起来像 SDK 崩了。
    dotnet "${DLL}" asr --audio "${W}/其实不存在的音频.pcm" > "${W}/badpath.log" 2>&1 || true
    # 模型清单子命令：★ 必须正好八个（每面一个），且与上面各命令实际用的默认值同源。
    dotnet "${DLL}" models > "${W}/models.log" 2>&1
  ) || { echo "  各步输出："; tail -4 "${W}"/*.log 2>/dev/null; die "真机闭环失败"; }

  size_of() { [[ -f "$1" ]] && wc -c < "$1" | tr -d ' ' || echo 0; }
  # 产物文件不存在是门禁自己写错了（文件名笔误、命令没跑到），不能伪装成「模型 0 字节」
  # 去怀疑服务端 —— 这次 omni35 就是这么误报过一次。
  must_file() { [[ -f "$1" && -f "$2" ]] \
    || die "真机闭环：缺产物或日志 $1 / $2（门禁笔误，不是模型问题）"; }
  grep -q "发布自检" "${W}/asr.log" || { cat "${W}/tts.log" "${W}/asr.log"; die "真机闭环回转文本不符"; }
  TTS_BYTES=$(size_of "${W}/a.pcm");  (( TTS_BYTES  > 0 )) || die "真机闭环：合成 0 字节（默认模型/音色被改坏？）"
  CHAT_BYTES=$(size_of "${W}/chat.pcm")
  TR_BYTES=$(size_of "${W}/tr.pcm")
  # 应答音频非空 + 这一轮真的等到 response.done + 示例没打印任何收尾警告
  (( CHAT_BYTES > 0 )) || { tail -6 "${W}/chat.log"; die "真机闭环：对话下行 0 字节（多半是没等本轮结束就 finish）"; }
  grep -q "本轮结束 status=completed" "${W}/chat.log" \
    || { tail -6 "${W}/chat.log"; die "真机闭环：对话这一轮没等到 response.done"; }
  if grep -q "注意：" "${W}/chat.log"; then tail -6 "${W}/chat.log"; die "真机闭环：对话收尾被截断或未开始"; fi
  (( TR_BYTES > 0 )) || { tail -6 "${W}/tr.log"; die "真机闭环：翻译下行 0 字节"; }
  grep -q "译文·定稿" "${W}/tr.log" || { tail -6 "${W}/tr.log"; die "真机闭环：翻译没有出定稿译文"; }
  if grep -q "注意：" "${W}/tr.log"; then tail -6 "${W}/tr.log"; die "真机闭环：翻译收尾被截断或未开始"; fi

  # —— Live 全双工方言：字幕、计费秒、应答字节，三样都要有 ——
  # 「没报错」不算过：duplex 会话空闲时服务端持续下静音占位帧，0 字幕也能攒出非零字节，
  # 所以字幕与定稿计费秒必须单独点名；等不到 session.closed 会在第 11 步命令处就挂红（240093）。
  for f in live live31; do
    must_file "${W}/${f}.pcm" "${W}/${f}.log"
    grep -q '\[答\]' "${W}/${f}.log" \
      || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 没出前台字幕（--front 组合或委派配置被改坏？）"; }
    grep -qE '会话结束：计费 [0-9.]+s' "${W}/${f}.log" \
      || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 没拿到 session.closed 的最终计费秒"; }
    (( $(size_of "${W}/${f}.pcm") > 0 )) \
      || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 应答音频 0 字节"; }
  done
  grep -qE '\[定稿 #[0-9]+ [0-9-]+-[0-9-]+ms\] [^ ]' "${W}/live_asr.log" \
    || { tail -6 "${W}/live_asr.log"; die "真机闭环：live 应答回转写没有非空定稿（下行不是真语音？）"; }
  # 字幕与回转写忽略标点比对：两边不是同一句话 = 字幕与音频不同源，文档口径失效
  python3 - "${W}" <<'PY' || die "真机闭环：Live 字幕与回转写不一致"
import pathlib, re, sys
from difflib import SequenceMatcher
w = pathlib.Path(sys.argv[1])
log = (w / 'live.log').read_text(errors='ignore')
segs = [s.split('\r')[-1] for s in log.splitlines() if '[答]' in s]
answer = segs[-1].split('[答]', 1)[1].strip() if segs else ''
# duplex 会话首尾是静音占位帧，回转写会先/后各出一条空定稿：取最长的一条非空定稿
fins = [re.sub(r'\[定稿[^\]]*\]\s*', '', l)
        for l in (w / 'live_asr.log').read_text(errors='ignore').splitlines() if '[定稿' in l]
said = max(fins, key=len) if fins else ''
norm = lambda s: re.sub(r'[\s，。、！？；：,.!?;:~—…-]', '', s)
a, b = norm(answer), norm(said)
print('  Live 字幕=%r / 回转写=%r' % (a[:20], b[:20]))
if len(a) < 4 or len(b) < 4:
    sys.exit('字幕或回转写太短（<4 字），闭环素材可疑')
r = SequenceMatcher(None, a, b).ratio()
if r < 0.5:
    sys.exit('字幕与回转写相似度 %.2f < 0.5' % r)
print('  Live 方言闭环：字幕/24k 应答/计费秒三项齐，回转写相似度 %.2f' % r)
PY

  # 实时识别：默认（streaming）出中间结果；-message 默认不出、显式 --intermediate 1 才出；
  # 三条链路的定稿都必须正好 1 条且非空（多出来的空定稿 = 尾静音被推成了几十秒）。
  n_lines() { grep -c "$1" "$2" 2>/dev/null || true; }
  ASR_PART=$(n_lines '\[中间\]' "${W}/asr.log");  ASR_FINAL=$(n_lines '\[定稿' "${W}/asr.log")
  MSG_PART=$(n_lines '\[中间\]' "${W}/msg.log");  MSG_FINAL=$(n_lines '\[定稿' "${W}/msg.log")
  INT_PART=$(n_lines '\[中间\]' "${W}/msg_int.log"); INT_FINAL=$(n_lines '\[定稿' "${W}/msg_int.log")
  printf '  实时识别 默认中间=%s/定稿=%s；-message 中间=%s/定稿=%s；-message --intermediate 1 中间=%s/定稿=%s\n' \
    "${ASR_PART}" "${ASR_FINAL}" "${MSG_PART}" "${MSG_FINAL}" "${INT_PART}" "${INT_FINAL}"
  (( ASR_PART > 0 )) || { tail -6 "${W}/asr.log"; die "真机闭环：默认实时识别模型不再下发中间结果（默认值被改坏？）"; }
  (( INT_PART > 0 )) || { tail -6 "${W}/msg_int.log"; die "真机闭环：--intermediate 1 没换来中间结果（与「支持的模型」的说法不符）"; }
  (( MSG_PART == 0 )) || { tail -6 "${W}/msg.log"; die "真机闭环：-message 不给 --intermediate 也下发了中间结果（文档说法失效）"; }
  for f in asr msg msg_int; do
    v=$(n_lines '\[定稿' "${W}/${f}.log")
    e=$(grep -cE '\[定稿 #[0-9]+ [0-9-]+-[0-9-]+ms\] *$' "${W}/${f}.log" 2>/dev/null || true)
    [[ "${v}" == 1 ]] || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 定稿 ${v} 条（应正好 1 条，多半是尾静音被整块重复推送）"; }
    [[ "${e}" == 0 ]] || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 出现 ${e} 条空文本定稿"; }
    grep -q "发布自检" "${W}/${f}.log" || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 回转文本不符"; }
  done
  printf '  合成 %s 字节 → 识别一致；对话下行 %s 字节（已等到 response.done）；翻译下行 %s 字节\n' \
    "${TTS_BYTES}" "${CHAT_BYTES}" "${TR_BYTES}"
  # 表里列的老模型：能连、能出非空定稿就算过（文本不校，见上面注释）
  for f in legacy_funasr legacy_paraformer; do
    grep -qE '\[定稿 #[0-9]+ [0-9-]+-[0-9-]+ms\] [^ ]' "${W}/${f}.log" \
      || { tail -6 "${W}/${f}.log"; die "真机闭环：「支持的模型」列的 ${f#legacy_} 没出非空定稿（文档与真机不符）"; }
  done
  printf '  「支持的模型」表内模型全部真机点名：默认 / -message / -message --intermediate 1 / fun-asr-realtime / paraformer-realtime-v2\n'

  # —— 清单里其余被文档点名的形态，也要在这里自己证明一次 ——
  n_lines() { grep -c "$1" "$2" 2>/dev/null || true; }
  bad=""
  [[ $(size_of "${W}/a8.pcm") -gt 0 ]] || bad="${bad} 8k合成0字节;"
  [[ $(n_lines '\[定稿' "${W}/asr8k.log") == 1 ]] || bad="${bad} 8k识别定稿不是1条;"
  # 每个型号都必须拿到非空音频，且不许出现音色类错误
  ti=0
  while [[ -f "${W}/ttsdef$((ti + 1)).pcm" || -f "${W}/ttsdef$((ti + 1)).log" ]]; do
    ti=$((ti + 1))
    # 必须 || true：set -e 下「赋值里的命令替换失败」会直接静默终止整个脚本，
    # 连门禁自己的错误汇总都打印不出来（这次就是这么断在第 11 步中间的）。
    nm=$(grep -m1 -oE 'model=[^ ]*' "${W}/ttsdef${ti}.log" | cut -d= -f2 || true)
    [[ $(size_of "${W}/ttsdef${ti}.pcm") -gt 0 ]] \
      || bad="${bad} ${nm:-ttsdef${ti}} 默认音色合成 0 字节（VerifiedTtsVoices 表配错？）;"
    if grep -qE "Engine return error code|InvalidParameter" "${W}/ttsdef${ti}.log" \
       && ! grep -q "合成完毕\|警告：已收到" "${W}/ttsdef${ti}.log"; then
      bad="${bad} ${nm:-ttsdef${ti}} 默认音色被服务端拒（Engine/InvalidParameter）;"
    fi
  done
  [[ ${ti} -ge 8 ]] || bad="${bad} 合成面只点名 ${ti} 个型号（清单里应有 8 个可用）;"
  grep -q "fixed=True" "${W}/flash.log" || bad="${bad} Flash面没出句子;"
  grep -q "音轨 0" "${W}/filetrans.log" || bad="${bad} 异步面(paraformer-v2)没出音轨;"
  grep -q "音轨 0" "${W}/ft_funasr.log" || bad="${bad} 异步面(fun-asr)没出音轨;"
  grep -q "fixed=True" "${W}/fl_funasrflash.log" || bad="${bad} fun-asr-flash-2026-06-15 没出句子;"
  if [[ -n $bad ]]; then tail -4 "${W}/asr8k.log" "${W}/tts_plus.log" "${W}/tts_v3plus.log" \
      "${W}/flash.log" "${W}/filetrans.log" "${W}/ft_funasr.log" "${W}/fl_funasrflash.log" \
      ; die "真机闭环：清单里的模型没全跑通 ——${bad}"; fi
  printf '  清单其余形态：8k识别=%s字节/%s条定稿；合成面默认音色逐个点名=%s个/成功%s个；Flash与paraformer-v2均出结果\n' \
    "$(size_of "${W}/a8.pcm")" "$(n_lines '\[定稿' "${W}/asr8k.log")" \
    "${ti}" "$(cat "${W}"/ttsdef*.log 2>/dev/null | grep -c '合成完毕\|警告：已收到' || true)"

  # —— Sambert 单发方言 ——
  # 默认 wav 非空 + 文件头与声明采样率一致 + 默认 --model 未漂移；
  # 名单逐个点名不许 0 字节；duplex 误调必须在本地被拦（护栏一失效，客户就会
  # 拿一句 InvalidParameter 去查网关，这正是这轮文档翻案前的原始事故）。
  [[ $(size_of "${W}/sambert.wav") -gt 0 ]] || { tail -6 "${W}/sambert.log"; die "真机闭环：Sambert 默认模型 0 字节"; }
  grep -q "WAV 文件头：16000 Hz" "${W}/sambert.log" \
    || { tail -6 "${W}/sambert.log"; die "真机闭环：Sambert wav 头与声明采样率不符（参数下发或升降采样变了？）"; }
  grep -q "model=sambert-zhichu-v1" "${W}/sambert.log" \
    || { tail -4 "${W}/sambert.log"; die "真机闭环：Sambert 默认 --model 不再是 sambert-zhichu-v1（与 14 篇文档脱钩）"; }
  sbbad=""
  sbi=0
  while [[ -f "${W}/sambert$((sbi + 1)).log" ]]; do
    sbi=$((sbi + 1))
    [[ $(size_of "${W}/sambert${sbi}.pcm") -gt 0 ]] \
      || sbbad="${sbbad} $(grep -m1 -oE 'model=[^ ]*' "${W}/sambert${sbi}.log" || echo sambert${sbi}) 0字节;"
  done
  [[ ${sbi} -ge 8 ]] || sbbad="${sbbad} Sambert 面只点名 ${sbi} 个（清单应有 8 个可用）;"
  grep -q "请改用" "${W}/sbmisuse.log" || sbbad="${sbbad} tts 不再本地拦截 sambert-* 误调;"
  [[ ! -f "${W}/sbmisuse.pcm" || $(size_of "${W}/sbmisuse.pcm") -eq 0 ]] \
    || sbbad="${sbbad} duplex 误调竟然产出了音频（方言差异没了？）;"
  [[ -z "${sbbad}" ]] || { tail -4 "${W}"/sambert*.log "${W}/sbmisuse.log"; die "真机闭环：Sambert ——${sbbad}"; }
  printf '  Sambert 单发方言：默认 wav=%s 字节（头 16000 Hz）；点名 %s 个型号全部出音频；tts 误调本地拦截 ✓\n' \
    "$(size_of "${W}/sambert.wav")" "${sbi}"
  printf '  fun-asr 族 6 个全部点名：实时 4 个（基名+8k+两快照）；异步 fun-asr=%s；Flash=%s\n' \
    "$(grep -m1 -oE '\[[0-9]+-[0-9]+ms\] .{0,16}' "${W}/ft_funasr.log")" \
    "$(grep -m1 -oE '.{0,12}fixed=True' "${W}/fl_funasrflash.log")"

  # 快照名：与裸名同一套协议，定稿必须正好 1 条非空（同 asr 的判据）
  for f in snap_funasr snap_8k; do
    v=$(n_lines '\[定稿' "${W}/${f}.log")
    e=$(grep -cE '\[定稿 #[0-9]+ [0-9-]+-[0-9-]+ms\] *$' "${W}/${f}.log" 2>/dev/null || true)
    [[ "${v}" == 1 && "${e}" == 0 ]] || { tail -6 "${W}/${f}.log"; die "真机闭环：快照 ${f} 定稿不是 1 条非空（平台清单说在售，那就必须能用）"; }
    grep -q "发布自检" "${W}/${f}.log" || { tail -4 "${W}/${f}.log"; die "真机闭环：快照 ${f} 回转文本不符"; }
  done
  # qwen3.8 翻译：不给 --voice，靠 demo 按模型补音色（补不上就是 0 字节 + Voice not supported）
  [[ $(size_of "${W}/tr38.pcm") -gt 0 ]] || { tail -6 "${W}/tr38.log"; die "真机闭环：qwen3.8 翻译 0 字节（默认音色兜底失效？）"; }
  if grep -qE "Voice .* is not supported" "${W}/tr38.log"; then tail -4 "${W}/tr38.log"; die "真机闭环：qwen3.8 翻译被服务端拒了音色"; fi
  # tts-next：实测常不回 task-finished，所以只判「音频是否到手」；0 字节才算失败
  (( $(size_of "${W}/next.pcm") > 0 )) || { tail -6 "${W}/tts_next.log"; die "真机闭环：qwen-audio-3.1-tts-next 0 字节音频"; }
  must_file "${W}/tr38.pcm" "${W}/tr38.log"
  must_file "${W}/next.pcm" "${W}/tts_next.log"
  for f in snap_funasr snap_8k; do must_file "${W}/a.pcm" "${W}/${f}.log"; done
  # omni 两条：CloseOnly 收尾也必须等到本轮 completed，且 3.8 那条不许再撞音色错误
  for f in omni35 omni38; do
    must_file "${W}/${f}.pcm" "${W}/${f}.log"
    [[ $(size_of "${W}/${f}.pcm") -gt 0 ]] || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 应答 0 字节（omni 收尾方式或音色兜底被改坏？）"; }
    grep -q "本轮结束 status=completed" "${W}/${f}.log" || { tail -6 "${W}/${f}.log"; die "真机闭环：${f} 没等到本轮 response.done"; }
    if grep -q "is not supported" "${W}/${f}.log"; then tail -4 "${W}/${f}.log"; die "真机闭环：${f} 音色被服务端拒了"; fi
  done
  printf '  平台在册新增项：快照2条定稿一致；qwen3.8译文 %s 字节；tts-next 音频 %s 字节；omni 3.5=%s / 3.8=%s 字节\n' \
    "$(size_of "${W}/tr38.pcm")" "$(size_of "${W}/next.pcm")" \
    "$(size_of "${W}/omni35.pcm")" "$(size_of "${W}/omni38.pcm")"

  # models 子命令的 ★ 必须正好每面一个，而且就是这次真机跑实际用的那些默认值：
  # 默认值散在六处硬写时出现过 help 与真机不一致，这里让交付 demo 自己校对自家清单。
  STAR=$(grep -cE '★ [a-z0-9]' "${W}/models.log")   # 只数清单行，标题与脚注里也带 ★
  (( STAR == 8 )) || { grep '★' "${W}/models.log"; die "真机闭环：models 清单的默认值标记应有 8 个，实际 ${STAR}"; }
  for pair in "asr:qwen-audio-3.1-asr-flash-streaming" "tts:qwen-audio-3.1-tts-flash" \
              "sambert:sambert-zhichu-v1" \
              "filetrans:qwen-audio-3.1-asr-flash-filetrans" "flash:qwen-audio-3.1-asr-flash" \
              "chat:qwen-audio-3.1-realtime-plus" "live:qwen-audio-3.1-live" \
              "translate:qwen3.5-livetranslate-flash-realtime"; do
    grep -q "★ ${pair#*:} " "${W}/models.log" \
      || { grep -E '★ [a-z0-9]' "${W}/models.log"; die "真机闭环：models 清单里 ${pair#*:} 不再是 ${pair%%:*} 的默认值（默认值被改了却没同步这里）"; }
  done
  for name in fun-asr fun-asr-realtime fun-asr-flash-8k-realtime \
              fun-asr-flash-2026-06-15 \
              fun-asr-realtime-2026-02-28 fun-asr-flash-8k-realtime-2026-01-28 \
              qwen-audio-3.1-tts-next qwen3.8-livetranslate-flash-realtime \
              qwen3.5-omni-plus-realtime-2026-03-15 qwen3.8-omni-flash-realtime \
              qwen-audio-3.1-live qwen-audio-4.0-live \
              qwen3-tts-flash cosyvoice-v3.5-flash sambert-zhichu-v1; do
    grep -q "$name" "${W}/models.log" \
      || { grep -c '^' "${W}/models.log" >/dev/null; die "真机闭环：models 清单里找不到 $name（表被删了？）"; }
  done
  printf '  models 清单自校：8 个 ★ 默认值与本次真机所用一致；快照/tts-next/反例条目均在册\n'
  # 缺文件必须是「用法有误」一行 + 无堆栈
  grep -q "用法有误" "${W}/badpath.log" \
    || { tail -6 "${W}/badpath.log"; die "真机闭环：拼错音频路径没有给出一行用法提示"; }
  if grep -qE "at DashScope|Unhandled exception|Stack trace" "${W}/badpath.log"; then
    tail -8 "${W}/badpath.log"; die "真机闭环：拼错音频路径仍在甩堆栈"
  fi
  printf '  交付 demo 默认模型：%s；缺文件路径给一行用法提示（无堆栈）\n' \
    "$(grep -o 'model=[^ ]* voice=[^ 。]*' "${W}/tts.log" | head -1)"
  rm -rf "${BUNDLE}/demo/DashScope.Cli/bin" "${BUNDLE}/demo/DashScope.Cli/obj" \
         "${BUNDLE}/demo/bin" "${BUNDLE}/demo/obj"
else
  echo "  跳过（加 --real-check 启用，需要联网与 DASHSCOPE_API_KEY）"
fi

# ---------------------------------------------------------------- 12. 校验值、压缩包、从 zip 复验
step 12 "生成校验值与压缩包"
# 门禁：交付目录必须只有「API 包 + 手工引用素材 + demo 源码 + 文档」。彩排与真机闭环
# 都会在 demo/ 下生成 bin/obj，漏清就会跟着 zip 出去（实测踩过：zip 从 165KB 涨到 749KB）
python3 - "${BUNDLE}" "${VERSION}" "${TFMS}" "${PACKAGE_ID}" "${ASSEMBLY}" <<'PY' || die "交付目录内容不符"
import pathlib, re, sys
bundle, version, tfms = pathlib.Path(sys.argv[1]), sys.argv[2], sys.argv[3].split(';')
package_id, assembly = sys.argv[4], sys.argv[5]
files = sorted(p.relative_to(bundle).as_posix() for p in bundle.rglob('*') if p.is_file())
allowed = {'usage.md', 'SHA256SUMS.txt', 'packages/%s.%s.nupkg' % (package_id, version)}
allowed |= {'sdk/%s/%s.%s' % (t, assembly, e) for t in tfms for e in ('dll', 'xml')}
BAD_DIR = re.compile(r'(^|/)(bin|obj|\.git|\.vs|\.vscode|TestResults)(/|$)')
extra = [f for f in files
         if f not in allowed
         and not (f.startswith('demo/') and (re.match(r'demo/(DashScope\.slnx|nuget\.config)$', f)
                                             or f.endswith(('.cs', '.csproj'))))]
assert not extra, '交付目录里有预期外的文件（构建产物没清干净）：%s' % extra
dirs = sorted({p.relative_to(bundle).as_posix() for p in bundle.rglob('*') if p.is_dir()})
bad = [d for d in dirs if BAD_DIR.search(d + '/')]
assert not bad, '交付目录里残留构建目录：%s' % bad
must = {'usage.md', 'packages/%s.%s.nupkg' % (package_id, version)} \
      | {'sdk/%s/%s.dll' % (t, assembly) for t in tfms}
assert must <= set(files), '交付目录缺少必需文件：%s' % sorted(must - set(files))
print('  %d 个文件，结构符合白名单；无 bin/obj 等构建残留' % len(files))
PY
( cd "${BUNDLE}" && find . -type f ! -name SHA256SUMS.txt -print0 | sort -z | xargs -0 shasum -a 256 > SHA256SUMS.txt )
( cd "${BUNDLE}" && shasum -a 256 -c SHA256SUMS.txt > /dev/null ) \
  || { ( cd "${BUNDLE}" && shasum -a 256 -c SHA256SUMS.txt ); die "校验值自校失败"; }
ZIP="${OUT}/${PACKAGE_ID}-${VERSION}.zip"
rm -f "${ZIP}"
( cd "${OUT}" && zip -qrX "$(basename "${ZIP}")" "${PACKAGE_ID}-${VERSION}" )
echo "  $(basename "${ZIP}")  $(size "${ZIP}") 字节"

# 客户拿到的是 zip，所以把它解到干净目录、自校校验值、再用同一个函数复验一遍：
# 证明压缩包本身自足（没漏文件、没损坏），而不只是发布机上的目录可用。
V="${OUT}/verify"; rm -rf "${V}"; mkdir -p "${V}"
( cd "${V}" && unzip -q "${ZIP}" ) || die "zip 解压失败"
( cd "${V}/${PACKAGE_ID}-${VERSION}" && shasum -a 256 -c SHA256SUMS.txt > /dev/null ) \
  || { ( cd "${V}/${PACKAGE_ID}-${VERSION}" && shasum -a 256 -c SHA256SUMS.txt ); die "解压后校验值不符"; }
echo "  解压后 SHA256SUMS 全部相符"
rehearse "${V}/${PACKAGE_ID}-${VERSION}" "zip 解包件"
rm -rf "${V}"

printf '\n\033[32m发布完成\033[0m  版本 %s / 提交 %s\n' "${VERSION}" "${HEAD_SHA:0:7}"
printf '  交付目录 %s\n' "${BUNDLE}"
printf '  压缩包   %s（%s 字节）\n' "${ZIP}" "$(size "${ZIP}")"
printf '  压缩包 sha256 %s\n\n' "$(shasum -a 256 "${ZIP}" | cut -d' ' -f1)"
( cd "${BUNDLE}" && find . -type f | sort | sed "s#^\.#  ${PACKAGE_ID}-${VERSION}#" )
printf '\n  客户侧校验：shasum -a 256 -c SHA256SUMS.txt\n'
if [[ -n "${GP:-}" ]]; then rm -rf "${GP}"; fi
# 发布过程的临时物清掉，只留交付目录与 zip（日志已经用过，出问题再跑就会重新生成）
rm -rf "${OUT}/last-test.log" "${OUT}/rehearsal.log" "${OUT}/closedloop"
