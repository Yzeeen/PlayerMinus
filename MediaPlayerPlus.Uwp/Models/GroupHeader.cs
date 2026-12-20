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

namespace MediaPlayerPlus.Uwp.Models
{
    /// <summary>音乐页分组的组头（按专辑/按艺术家时插入列表）。</summary>
    public sealed class GroupHeader
    {
        public GroupHeader(string title) { Title = title; }
        public string Title { get; set; }
    }
}
