#!/usr/bin/env python3
# Copyright (c) Alibaba, Inc. and its affiliates.
"""
把 usage.md 里每个 ```csharp 代码块真的编译一遍。

文档样例是客户最先抄的东西：成员名写错、using / await using 用错
（IDisposable 与 IAsyncDisposable 的区别）、缺 using System.Linq 之类，
只有对着发布出来的 dll 编译才能发现。发布脚本第 9 步调用本文件，
所以文档漂移不会跟着交付包出去。

用法：
    python3 scripts/usage_samples.py --usage-md usage.md --dll src/DashScope/bin/Release/net8.0/DashScope.dll

跨样例引用的变量（pcm / player / asr ...）用桩补齐：样例自己声明过的就不补，
桩本身也走同一套公开 API，所以桩写错也会暴露出来。
"""
import argparse
import io
import os
import re
import shutil
import subprocess
import sys
import tempfile

STUBS = {
    'pcm': 'byte[] pcm = Array.Empty<byte>();',
    'segments': 'IReadOnlyList<string> segments = Array.Empty<string>();',
    'synthesizer': 'var synthesizer = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions());',
    'request': 'var request = new FlashTranscriptionRequest { Audio = "audio.pcm" };',
    'options': 'var options = new QwenRealtimeConversationOptions();',
    'asr': 'await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions { SampleRate = 16000 });',
    'flash': 'using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions());',
    'ft': 'using var ft = new FunAsrFileTranscriber(new FileTranscriberOptions());',
    'chat': 'await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions());',
    'live': 'await using var live = new QwenLiveConversation(new QwenLiveConversationOptions());',
    'tr': 'await using var tr = new QwenLiveTranslator(new QwenLiveTranslateOptions());',
}

USINGS = '''using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using DashScope;
using DashScope.Qwen;
using DashScope.Speech;
using DashScope.Transcription;
'''

HELPER = '''
internal sealed class Player
{
    public void Feed(byte[] pcm) { }
    public void Feed(ReadOnlySpan<byte> pcm) { }
}

internal static class Ctx
{
    public static readonly Player Player = new();
}
'''

# 文档里的样例自带 using 行，嵌进方法体就是语法错误，需要提到文件顶部
USING_RE = re.compile(r'^using\s+(?!var\b|static\b|unchecked\b)([A-Za-z_][\w.]*)\s*;\s*$')


def split_usings(block):
    head, body = [], []
    for ln in block.split('\n'):
        m = USING_RE.match(ln.strip())
        if m:
            head.append(ln.strip())
        else:
            body.append(ln)
    return head, '\n'.join(body).strip()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--usage-md', required=True)
    ap.add_argument('--dll', required=True)
    ap.add_argument('--tfm', default='net8.0', help='编译样例用的目标框架，需与 --dll 对应')
    ap.add_argument('--keep', default='', help='把生成的工程保留到该目录（排障用）')
    a = ap.parse_args()

    for p in (a.usage_md, a.dll):
        if not os.path.isfile(p):
            print('找不到 %s' % p, file=sys.stderr)
            return 2
    dll = os.path.abspath(a.dll)

    doc = io.open(a.usage_md, encoding='utf-8').read()
    blocks = re.findall(r'```csharp\n(.*?)```', doc, re.S)
    if not blocks:
        print('usage.md 里一个 csharp 代码块都没有，检查文档是否被截断', file=sys.stderr)
        return 1

    work = tempfile.mkdtemp(prefix='usage-samples-')
    if a.keep:
        shutil.rmtree(a.keep, ignore_errors=True)
        work = a.keep
    os.makedirs(os.path.join(work, 'src'), exist_ok=True)

    for i, raw in enumerate(blocks, 1):
        leftover = sorted(set(re.findall(r'\{\{[A-Z_]+\}\}', raw)))
        if leftover:
            # 发布路径里第 8 步已经替换过占位符；开发者直接跑仓库版文档时会遇到
            # 残留（通常在注释里）。填个中性值继续编译，同时提示，别让门禁变成跑不动。
            print('  提示：样例 %d 有未替换的占位符 %s，按字面量替换后继续编译'
                  % (i, leftover), file=sys.stderr)
            raw = re.sub(r'\{\{[A-Z_]+\}\}', '0', raw)
        extra, body = split_usings(raw)
        head = [u for u in extra if u.replace('using ', '') not in USINGS]
        lines = ['// usage.md 代码块 %d' % i, USINGS + ''.join(u + '\n' for u in head),
                 'internal static class Sample%02d' % i, '{', HELPER,
                 '  public static async Task Run()', '  {',
                 '    var player = Ctx.Player;']
        for name, decl in STUBS.items():
            # 样例自己声明过的（出现过 `名字 =`）就不补，避免重复局部变量
            if not re.search(r'\b%s\b\s*=' % name, body):
                lines.append('    %s' % decl)
        lines.append(body)
        lines.append('  }')
        lines.append('}')
        io.open(os.path.join(work, 'src', 'Sample%02d.cs' % i), 'w',
                encoding='utf-8', newline='\n').write('\n'.join(lines) + '\n')

    io.open(os.path.join(work, 'usage.csproj'), 'w', encoding='utf-8', newline='\n').write(
        '<Project Sdk="Microsoft.NET.Sdk">\n'
        '  <PropertyGroup>\n'
        '    <TargetFramework>%s</TargetFramework>\n'
        '    <Nullable>enable</Nullable>\n'
        '    <ImplicitUsings>disable</ImplicitUsings>\n'
        '    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n'
        '    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n'
        '    <!-- 样例是片段，不是完整程序：未使用变量/无 await 的 async 是预期内的 -->\n'
        '    <NoWarn>CS0219;CS1998;CS8321;CS0168;CS0162</NoWarn>\n'
        '  </PropertyGroup>\n'
        '  <ItemGroup>\n'
        '    <Compile Include="src/*.cs" />\n'
        '  </ItemGroup>\n'
        '  <ItemGroup>\n'
        '    <Reference Include="DashScope"><HintPath>%s</HintPath></Reference>\n'
        '  </ItemGroup>\n'
        '</Project>\n' % (a.tfm, dll))

    r = subprocess.run(['dotnet', 'build', os.path.join(work, 'usage.csproj'),
                        '-c', 'Release', '-v', 'q', '--nologo'],
                       capture_output=True, text=True)
    out = (r.stdout or '') + (r.stderr or '')
    errs = {}
    for f, ln, msg in re.findall(r'(src/Sample\d+\.cs)\((\d+),\d+\): (error [^\[]*)', out):
        errs['%s:%s' % (f, ln)] = msg.strip()
    if r.returncode == 0 and not errs:
        print('  %d 个文档样例全部编译通过（对着 %s）' % (len(blocks), os.path.basename(dll)))
        if not a.keep:
            shutil.rmtree(work, ignore_errors=True)
        return 0
    print('  文档样例编译失败 %d 处：' % len(errs), file=sys.stderr)
    for k in sorted(errs):
        print('   %s  %s' % (k, errs[k]), file=sys.stderr)
    if not errs:
        print(out[-2000:], file=sys.stderr)
    return 1


if __name__ == '__main__':
    sys.exit(main())
