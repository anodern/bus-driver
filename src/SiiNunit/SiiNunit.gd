#extends Node
#class_name SiiNunit
#
#var unit = {}
#
#func loadFile():
	#print('load sii')
	#
	#var file = File.new()
	#file.open("./base/city1r.sii", File.READ)
	#var content = file.get_as_text()
	#file.close()
	#
	#if content.find('SiiNunit') == -1:
		#Console.write_line('Not a SiiNunit file.')
	#
	#content = content.replace('\r', '\n')
	#content = content.replace('\n\n', '\n')
	#content = content.replace('\t', '')
	#content = content.dedent()
	#content = removeComment(content)  # 删除注释
	#
	#var leftIndex = content.find('{')
	#var rightIndex = -1
	#content = content.substr(leftIndex+1, content.rfind('}')-leftIndex-1)  # 提取siinunit
	#
	#leftIndex = content.find('{')
	#while leftIndex >=0 :
		#var typeAndName = content.substr(rightIndex+1, leftIndex - rightIndex -1).replace('\n','').replace(' ','')
		#var cIndex = typeAndName.rfind(':')
		#var typeName = typeAndName.substr(0, cIndex).replace('\n','').replace(' ','')
		#var className = typeAndName.substr(cIndex+1).replace('\n','').replace(' ','')
		#
		#rightIndex = content.find('}', leftIndex)
		#unit[className] = {
			#'type': typeName,
			#'data': loadSub(content.substr(leftIndex+1, rightIndex - leftIndex-1))
		#}
		#leftIndex = content.find('{', rightIndex)
	#
	#Console.write_line(unit)
				#
				#
## 清除注释
#static func removeComment(content):
	#var newlineIndex = -1
	#var commentIndex
	#commentIndex = content.find('#')
	#while commentIndex >= 0:
		#newlineIndex = content.find('\n', commentIndex)
		#content.erase(commentIndex, newlineIndex-commentIndex)
		#commentIndex = content.find('#', commentIndex)
		#
	#commentIndex = content.find('//')
	#while commentIndex >= 0:
		#newlineIndex = content.find('\n', commentIndex)
		#content.erase(commentIndex, newlineIndex-commentIndex)
		#commentIndex = content.find('//', commentIndex)
		#
	#commentIndex = content.find('/*')
	#while commentIndex >= 0:
		#newlineIndex = content.find('*/', commentIndex)
		#content.erase(commentIndex, newlineIndex+2 -commentIndex)
		#commentIndex = content.find('/*', commentIndex)
	#
	#return content
#
## 加载子块
#static func loadSub(text: String):
	#var res = {}
	#
	#text = text.replace('\t','').replace(' ','')
	#var lines = text.split('\n', false)
	#for line in lines:
		#var cIndex = line.find(':')
		#if cIndex <0:
			#Console.write_line('this line has no content:(%s)' % line)
			#continue
			#
		#var key = line.substr(0, cIndex)
		#var value = line.substr(cIndex+1)
		#
		#var kIndex0 = key.find('[')
		#if kIndex0 >= 0:
			## 数组条目
			#var arrayName = key.substr(0, kIndex0)
			#if arrayName in res:
				#if typeof(res[arrayName]) != TYPE_ARRAY:
					## 已读取到size，但未建立数组
					#var arraySize = int(res[arrayName])
					#res[arrayName] = []
					#res[arrayName].resize(arraySize)
			#else:
				## 未提供size
				#res[arrayName] = []
			#
			#var kIndex1 = key.find(']')
			#var index_str = key.substr(kIndex0+1, kIndex1-kIndex0-1).replace(' ','')
			#if index_str == '':
				## 无序数组
				#var hasEmpty = false
				#for i in len(res[arrayName]):
					#if res[arrayName][i] == null:
						#hasEmpty = true
						#res[arrayName][i] = value
						#break
				#if not hasEmpty:
					#res[arrayName].append(value)
			#else:
				## 有序数组
				#var index = int(index_str)
				#if index < len(res[arrayName]):
					#res[arrayName][index] = value
				#else:
					#res[arrayName].append(value)
		#else:
			## 非数组条目
			#res[key] = value
	#return res
