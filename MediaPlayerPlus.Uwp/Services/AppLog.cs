// PlayerMinus
// Copyright (C) 2026 Yzeeen
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.IO;
using Windows.Storage;

namespace MediaPlayerPlus.Uwp.Services
{
    /// <summary>
    /// 轻量运行日志：内存环形缓冲（最近 200 条）+ 同步追加到 LocalFolder\app.log。
    /// 供设置页「诊断」查看/复制，以及崩溃时留痕。
    /// </summary>
    public static class AppLog
    {
        private const int MaxLines = 200;
        private static readonly object Gate = new();
        private static readonly Queue<string> Recent = new();

        public static void Log(string message)
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
            lock (Gate)
            {
                Recent.Enqueue(line);
                while (Recent.Count > MaxLines) Recent.Dequeue();
            }
            try
            {
                var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "app.log");
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch { }
        }

        public static IReadOnlyList<string> GetRecentLines()
        {
            lock (Gate)
            {
                return new List<string>(Recent);
            }
        }
    }
}
